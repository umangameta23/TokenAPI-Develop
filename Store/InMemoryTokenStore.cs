using System.Collections.Concurrent;
using TokenFlow.Api.Contracts;
using static TokenFlow.Api.Contracts.TenantContract;

namespace TokenFlow.Api.Store;

public sealed record QueueRecord(Guid Id, Guid TenantId, string Name, string Prefix, bool CatalogEnabled, IReadOnlyList<FormFieldSchema> Fields);

public sealed class InMemoryTokenStore : ITokenStore
{
    private readonly ConcurrentDictionary<Guid, string> _tenants = new();
    private readonly ConcurrentDictionary<Guid, TenantDto> _tenantsDto = new();
    private readonly ConcurrentDictionary<Guid, QueueRecord> _queues = new();
    private readonly ConcurrentDictionary<Guid, SubscriptionDto> _subscriptions = new();
    private readonly ConcurrentDictionary<string, int> _counters = new();
    private readonly ConcurrentDictionary<Guid, List<TokenDto>> _tokensByTenant = new();
    private readonly ConcurrentDictionary<string, DailyWrapUpDto> _wrapups = new();
    private readonly ConcurrentDictionary<Guid, List<CatalogItemDto>> _catalogByTenant = new();

    public InMemoryTokenStore()
    {
        var clinicTenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var clinicQueue = Guid.Parse("11111111-1111-1111-1111-111111111111");
        _tenants[clinicTenant] = "City Care OPD";
        _queues[clinicQueue] = new(clinicQueue, clinicTenant, "General OPD", "A", false,
        [
            new("visit", "Visit Type", "select", true, ["New", "Follow-up"])
        ]);
        _subscriptions[clinicTenant] = new(clinicTenant, PlanCode.Free, SubscriptionStatus.Active, 1, false, false, null);
        _tokensByTenant[clinicTenant] = [];

        var restTenant = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var restQueue = Guid.Parse("22222222-2222-2222-2222-222222222222");
        _tenants[restTenant] = "Joshi Wadewale Demo";
        _queues[restQueue] = new(restQueue, restTenant, "Counter & KDS", "T", true,
        [
            new("table", "Table / Takeaway #", "text", false)
        ]);
        _subscriptions[restTenant] = new(restTenant, PlanCode.Pro, SubscriptionStatus.Active, 365, true, true, DateTimeOffset.UtcNow.AddDays(30));
        _tokensByTenant[restTenant] = [];
    }

    public EnrollTenantResponse EnrollTenant(EnrollTenantRequest req)
    {
        var tenantId = Guid.NewGuid();
        var queueId = Guid.NewGuid();
        var policy = PlanCatalog.For(req.Plan);

        _tenants[tenantId] = req.Name.Trim();
        _queues[queueId] = new(
            queueId,
            tenantId,
            string.IsNullOrWhiteSpace(req.DefaultQueueName) ? "Main Queue" : req.DefaultQueueName.Trim(),
            string.IsNullOrWhiteSpace(req.Prefix) ? "Q" : req.Prefix.Trim().ToUpperInvariant(),
            req.Mode == BusinessMode.OrderQueue,
            [new("notes", "Notes", "text", false)]
        );

        var sub = new SubscriptionDto(
            tenantId,
            req.Plan,
            SubscriptionStatus.Active,
            policy.MaxHistoryDays,
            policy.CanExport,
            req.WhatsAppAddon && policy.WhatsApp,
            null
        );
        _subscriptions[tenantId] = sub;
        _tokensByTenant[tenantId] = [];

        return new(tenantId, queueId, req.Name.Trim(), req.Mode, sub);
    }

    public SubscriptionDto? GetSubscription(Guid tenantId) =>
        _subscriptions.TryGetValue(tenantId, out var sub) ? sub : null;

    public QueueRecord? GetQueue(Guid tenantId, Guid queueId) =>
        _queues.TryGetValue(queueId, out var q) && q.TenantId == tenantId ? q : null;

    public TokenDto CreateToken(QueueRecord queue, CreateTokenRequest req)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var key = $"{queue.TenantId}:{queue.Id}:{today:yyyy-MM-dd}";
        var seq = _counters.AddOrUpdate(key, 1, (_, prev) => prev + 1);

        var items = req.Items ?? [];
        var subtotal = items.Sum(i => i.UnitPriceMinor * Math.Max(1, i.Quantity));

        var dto = new TokenDto(
            Id: Guid.NewGuid(),
            TenantId: queue.TenantId,
            QueueId: queue.Id,
            StationId: req.StationId,
            TokenCode: $"{queue.Prefix}-{seq:000}",
            Status: "WAITING",
            CustomerName: req.CustomerName,
            CustomerPhoneE164: req.CustomerPhoneE164,
            Metadata: req.Metadata ?? [],
            Items: items,
            SubtotalMinor: subtotal,
            TotalMinor: subtotal,
            ServiceDate: today,
            CreatedAt: DateTimeOffset.UtcNow,
            IsPaid: false
        );

        var list = _tokensByTenant.GetOrAdd(queue.TenantId, _ => []);
        lock (list) list.Add(dto);
        return dto;
    }

    public IReadOnlyList<TokenDto> GetTokens(Guid tenantId) =>
        _tokensByTenant.TryGetValue(tenantId, out var list) ? list.ToArray() : [];

    public TokenDto? UpdateStatus(Guid tenantId, Guid tokenId, UpdateTokenStatusRequest req)
    {
        if (!_tokensByTenant.TryGetValue(tenantId, out var list)) return null;
        lock (list)
        {
            var idx = list.FindIndex(t => t.Id == tokenId);
            if (idx < 0) return null;
            var updated = list[idx] with
            {
                Status = req.Status.ToUpperInvariant(),
                StationId = req.StationId ?? list[idx].StationId
            };
            list[idx] = updated;
            return updated;
        }
    }

    public Task<TokenDto?> SetTokenPaymentAsync(
        Guid tenantId,
        Guid tokenId,
        bool isPaid,
        CancellationToken ct = default)
    {
        if (!_tokensByTenant.TryGetValue(tenantId, out var list))
            return Task.FromResult<TokenDto?>(null);

        lock (list)
        {
            var idx = list.FindIndex(t => t.Id == tokenId);
            if (idx < 0) return Task.FromResult<TokenDto?>(null);

            var updated = list[idx] with { IsPaid = isPaid };
            list[idx] = updated;
            return Task.FromResult<TokenDto?>(updated);
        }
    }

    public Task ResetSequenceAsync(
        Guid tenantId,
        string serviceDate,
        CancellationToken ct = default)
    {
        var suffix = $":{tenantId}:";
        foreach (var key in _counters.Keys.ToArray())
        {
            if (key.Contains(suffix, StringComparison.Ordinal) &&
                key.EndsWith($":{serviceDate}", StringComparison.Ordinal))
            {
                _counters[key] = 0;
            }
        }

        return Task.CompletedTask;
    }

    public DailyWrapUpDto ComputeWrapUp(Guid tenantId, DateOnly serviceDate, bool isArchivedForTenant)
    {
        var tokens = GetTokens(tenantId).Where(t => t.ServiceDate == serviceDate).ToArray();
        var wrapup = new DailyWrapUpDto(
            TenantId: tenantId,
            ServiceDate: serviceDate,
            TotalTokens: tokens.Length,
            CompletedTokens: tokens.Count(t => t.Status == "DONE"),
            CancelledTokens: tokens.Count(t => t.Status == "CANCELLED"),
            TotalAmountMinor: tokens.Where(t => t.Status != "CANCELLED").Sum(t => t.TotalMinor),
            IsArchivedForTenant: isArchivedForTenant,
            WrappedAt: DateTimeOffset.UtcNow
        );
        _wrapups[$"{tenantId}:{serviceDate:yyyy-MM-dd}"] = wrapup;
        return wrapup;
    }

    public Task<EnrollTenantResponse> EnrollTenantAsync(EnrollTenantRequest req, CancellationToken ct = default) =>
        Task.FromResult(EnrollTenant(req));

    public Task<SubscriptionDto?> GetSubscriptionAsync(Guid tenantId, CancellationToken ct = default) =>
        Task.FromResult(GetSubscription(tenantId));

    public Task<QueueRecord?> GetQueueAsync(Guid tenantId, Guid queueId, CancellationToken ct = default) =>
        Task.FromResult(GetQueue(tenantId, queueId));

    public Task<TokenDto> CreateTokenAsync(QueueRecord queue, CreateTokenRequest req, CancellationToken ct = default) =>
        Task.FromResult(CreateToken(queue, req));

    public Task<IReadOnlyList<TokenDto>> GetTokensAsync(Guid tenantId, CancellationToken ct = default) =>
        Task.FromResult(GetTokens(tenantId));

    public Task<TokenDto?> UpdateStatusAsync(Guid tenantId, Guid tokenId, UpdateTokenStatusRequest req, CancellationToken ct = default) =>
        Task.FromResult(UpdateStatus(tenantId, tokenId, req));

    public Task<DailyWrapUpDto> UpsertWrapUpAsync(Guid tenantId, DateOnly serviceDate, bool isArchivedForTenant, CancellationToken ct = default) =>
        Task.FromResult(ComputeWrapUp(tenantId, serviceDate, isArchivedForTenant));

    public Task<IReadOnlyList<CatalogItemDto>> GetCatalogAsync(
        Guid tenantId,
        bool activeOnly = true,
        CancellationToken ct = default)
    {
        if (!_catalogByTenant.TryGetValue(tenantId, out var items))
            return Task.FromResult<IReadOnlyList<CatalogItemDto>>([]);

        IEnumerable<CatalogItemDto> query = items;
        if (activeOnly)
            query = query.Where(x => x.IsActive);

        IReadOnlyList<CatalogItemDto> result = query
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Name)
            .ToArray();

        return Task.FromResult(result);
    }

    public Task<CatalogItemDto> AddCatalogItemAsync(
        Guid tenantId,
        UpsertCatalogItemRequest req,
        CancellationToken ct = default)
    {
        var list = _catalogByTenant.GetOrAdd(tenantId, static _ => []);

        var item = new CatalogItemDto(
            Id: Guid.NewGuid(),
            TenantId: tenantId,
            SkuCode: string.IsNullOrWhiteSpace(req.SkuCode) ? null : req.SkuCode.Trim(),
            Name: req.Name.Trim(),
            Category: string.IsNullOrWhiteSpace(req.Category) ? null : req.Category.Trim(),
            UnitPriceMinor: Math.Max(0, req.UnitPriceMinor),
            IsActive: req.IsActive,
            SortOrder: req.SortOrder);

        list.Add(item);
        return Task.FromResult(item);
    }

    public Task<IReadOnlyList<TenantDto>> ListTenantsAsync(string? postalCode = null, string? city = null, string? mode = null, bool includeInactive = false, CancellationToken ct = default)
    {
        IEnumerable<TenantDto> query = _tenantsDto.Values.Where(t => includeInactive || t.IsActive);

        if (!string.IsNullOrWhiteSpace(postalCode))
        {
            var pin = postalCode.Trim();
            query = query.Where(t => string.Equals(t.PostalCode, pin, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(city))
        {
            var normalizedCity = city.Trim();
            query = query.Where(t => t.City is not null && string.Equals(t.City, normalizedCity, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(mode))
        {
            var normalizedMode = mode.Trim();
            query = query.Where(t => string.Equals(t.Mode, normalizedMode, StringComparison.OrdinalIgnoreCase));
        }

        IReadOnlyList<TenantDto> result = query.OrderBy(t => t.Name).ToArray();
        return Task.FromResult(result);
    }

    public Task<bool> SetTenantActiveAsync(Guid tenantId, bool isActive, CancellationToken ct = default)
    {
        if (!_tenantsDto.TryGetValue(tenantId, out var existing))
            return Task.FromResult(false);

        _tenantsDto[tenantId] = existing with { IsActive = isActive };
        return Task.FromResult(true);
    }

    public Task<bool> UpdatePlanAsync(Guid tenantId, PlanCode plan, CancellationToken ct)
    {
        if (!_subscriptions.TryGetValue(tenantId, out var current))
            return Task.FromResult(false);

        var limits = PlanCatalog.For(plan);
        _subscriptions[tenantId] = current with
        {
            Plan = plan,
            MaxHistoryDays = limits.MaxHistoryDays,
            CanExportReports = limits.CanExport,
            WhatsAppEnabled = limits.WhatsApp
        };

        return Task.FromResult(true);
    }

    public Task<CatalogItemDto?> UpdateCatalogItemAsync(
        Guid tenantId,
        Guid itemId,
        UpdateCatalogItemRequest req,
        CancellationToken ct = default)
    {
        if (!_catalogByTenant.TryGetValue(tenantId, out var list))
            return Task.FromResult<CatalogItemDto?>(null);

        lock (list)
        {
            var idx = list.FindIndex(x => x.Id == itemId);
            if (idx < 0)
                return Task.FromResult<CatalogItemDto?>(null);

            var current = list[idx];
            var updated = current with
            {
                Name = req.Name.Trim(),
                Category = string.IsNullOrWhiteSpace(req.Category) ? null : req.Category.Trim(),
                UnitPriceMinor = Math.Max(0, req.UnitPriceMinor),
                IsActive = req.IsActive ?? current.IsActive
            };

            list[idx] = updated;
            return Task.FromResult<CatalogItemDto?>(updated);
        }
    }
}