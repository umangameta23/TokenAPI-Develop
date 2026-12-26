using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TokenFlow.Api.Contracts;
using TokenFlow.Api.Data;
using static TokenFlow.Api.Contracts.TenantContract;

namespace TokenFlow.Api.Store;

public sealed class PostgresTokenStore(TokenFlowDbContext db) : ITokenStore
{
  public async Task<EnrollTenantResponse> EnrollTenantAsync(EnrollTenantRequest req, CancellationToken ct = default)
  {
    var tenantId = Guid.NewGuid();
    var queueId = Guid.NewGuid();
    var policy = PlanCatalog.For(req.Plan);
    var modeStr = req.Mode == BusinessMode.OrderQueue ? "order_queue" : "queue_only";

    var slug = BuildSlug(req.Slug, req.Name, tenantId);

    db.Tenants.Add(new TenantEntity
    {
      Id = tenantId,
      Slug = slug,
      Name = req.Name.Trim(),
      BusinessMode = modeStr,
      Plan = req.Plan.ToString().ToUpperInvariant(),
      HandoffTarget = string.IsNullOrWhiteSpace(req.HandoffTarget)
          ? (string.IsNullOrWhiteSpace(req.DefaultQueueName) ? "Main Queue" : req.DefaultQueueName.Trim())
          : req.HandoffTarget.Trim(),
      Locality = req.Locality?.Trim(),
      City = req.City?.Trim(),
      PostalCode = req.PostalCode?.Trim(),
      CurrencyCode = "INR",
      IsActive = true,
      Latitude = req.Latitude,
      Longitude = req.Longitude,
      AdminEmail = req.AdminEmail?.Trim(),
      AdminMobile = req.AdminMobile?.Trim(),
      CreatedAt = DateTimeOffset.UtcNow
    });

    // Commit parent tenant first so queues_tenant_id_fkey always passes
    await db.SaveChangesAsync(ct);

    var defaultFields = new[] { new FormFieldSchema("notes", "Notes", "text", false) };
    db.Queues.Add(new QueueEntity
    {
      Id = queueId,
      TenantId = tenantId,
      Name = string.IsNullOrWhiteSpace(req.DefaultQueueName) ? "Main Queue" : req.DefaultQueueName.Trim(),
      Prefix = string.IsNullOrWhiteSpace(req.Prefix) ? "Q" : req.Prefix.Trim().ToUpperInvariant(),
      FormSchemaJson = JsonSerializer.Serialize(defaultFields),
      CatalogEnabled = req.Mode == BusinessMode.OrderQueue
    });

    var subEntity = new TenantSubscriptionEntity
    {
      TenantId = tenantId,
      PlanCode = req.Plan.ToString().ToUpperInvariant(),
      Status = "ACTIVE",
      MaxHistoryDays = policy.MaxHistoryDays,
      CanExportReports = policy.CanExport,
      WhatsAppEnabled = req.WhatsAppAddon && policy.WhatsApp,
      WhatsAppQuotaTotal = 100,
      WhatsAppQuotaUsed = 0
    };
    db.TenantSubscriptions.Add(subEntity);

    await db.SaveChangesAsync(ct);

    var subDto = new SubscriptionDto(
        tenantId, req.Plan, SubscriptionStatus.Active,
        subEntity.MaxHistoryDays, subEntity.CanExportReports, subEntity.WhatsAppEnabled, null);

    return new EnrollTenantResponse(tenantId, queueId, req.Name.Trim(), req.Mode, subDto);
  }

  public async Task<SubscriptionDto?> GetSubscriptionAsync(Guid tenantId, CancellationToken ct = default)
  {
    var s = await db.TenantSubscriptions.AsNoTracking()
        .FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
    if (s is null) return null;

    Enum.TryParse<PlanCode>(s.PlanCode, true, out var plan);
    Enum.TryParse<SubscriptionStatus>(s.Status, true, out var status);
    return new SubscriptionDto(tenantId, plan, status, s.MaxHistoryDays, s.CanExportReports, s.WhatsAppEnabled, null);
  }

  public async Task<QueueRecord?> GetQueueAsync(Guid tenantId, Guid queueId, CancellationToken ct = default)
  {
    var q = await db.Queues.AsNoTracking()
        .FirstOrDefaultAsync(x => x.Id == queueId && x.TenantId == tenantId, ct);
    if (q is null) return null;

    var fields = JsonSerializer.Deserialize<FormFieldSchema[]>(q.FormSchemaJson) ?? [];
    return new QueueRecord(q.Id, q.TenantId, q.Name, q.Prefix, q.CatalogEnabled, fields);
  }

  public async Task<TokenDto> CreateTokenAsync(QueueRecord queue, CreateTokenRequest req, CancellationToken ct = default)
  {
    var today = DateOnly.FromDateTime(DateTime.UtcNow);
    var now = DateTimeOffset.UtcNow;

    var seqEntity = await db.TenantTokenSequences
        .FirstOrDefaultAsync(s => s.TenantId == queue.TenantId && s.ServiceDate == today, ct);

    int seq;
    if (seqEntity is null)
    {
      var existingCount = await db.Tokens.CountAsync(
          t => t.TenantId == queue.TenantId && t.QueueId == queue.Id && t.ServiceDate == today, ct);
      seq = existingCount + 1;
      db.TenantTokenSequences.Add(new TenantTokenSequenceEntity
      {
        TenantId = queue.TenantId,
        ServiceDate = today,
        LastSequence = seq,
        UpdatedAt = now
      });
    }
    else
    {
      seq = seqEntity.LastSequence + 1;
      seqEntity.LastSequence = seq;
      seqEntity.UpdatedAt = now;
    }

    var items = req.Items ?? [];
    var subtotal = items.Sum(i => Math.Max(0L, i.UnitPriceMinor) * Math.Max(1, i.Quantity));
    var tokenId = Guid.NewGuid();

    var entity = new TokenEntity
    {
      Id = tokenId,
      TenantId = queue.TenantId,
      QueueId = queue.Id,
      TokenCode = $"{queue.Prefix}-{seq:000}",
      Status = "WAITING",
      IsPaid = false,
      IsValidated = false,
      CustomerName = req.CustomerName.Trim(),
      CustomerPhoneE164 = req.CustomerPhoneE164?.Trim(),
      MetadataJson = JsonSerializer.Serialize(req.Metadata ?? new Dictionary<string, object?>()),
      TotalMinor = subtotal,
      ServiceDate = today,
      CreatedAt = now,
      Items = items.Select(i => new TokenItemEntity
      {
        Id = Guid.NewGuid(),
        TokenId = tokenId,
        TenantId = queue.TenantId,
        ItemName = i.ItemName,
        Quantity = Math.Max(1, i.Quantity),
        UnitPriceMinor = Math.Max(0L, i.UnitPriceMinor),
        Notes = string.IsNullOrWhiteSpace(i.Notes) ? null : i.Notes.Trim()
      }).ToList()
    };

    db.Tokens.Add(entity);
    await db.SaveChangesAsync(ct);

    return MapTokenDto(entity, req.StationId);
  }

  public async Task<IReadOnlyList<TokenDto>> GetTokensAsync(Guid tenantId, CancellationToken ct = default)
  {
    var rows = await db.Tokens.AsNoTracking()
        .Include(t => t.Items)
        .Where(t => t.TenantId == tenantId)
        .OrderBy(t => t.CreatedAt)
        .ToListAsync(ct);

    return rows.Select(t => MapTokenDto(t)).ToArray();
  }

  public async Task<TokenDto?> UpdateStatusAsync(Guid tenantId, Guid tokenId, UpdateTokenStatusRequest req, CancellationToken ct = default)
  {
    var entity = await db.Tokens.Include(t => t.Items)
        .FirstOrDefaultAsync(t => t.Id == tokenId && t.TenantId == tenantId, ct);
    if (entity is null) return null;

    entity.Status = req.Status.ToUpperInvariant();
    if (req.CounterId.HasValue)
      entity.CounterId = req.CounterId.Value;

    await db.SaveChangesAsync(ct);
    return MapTokenDto(entity, req.StationId);
  }

  public async Task<TokenDto?> SetTokenPaymentAsync(Guid tenantId, Guid tokenId, bool isPaid, CancellationToken ct = default)
  {
    var entity = await db.Tokens.Include(t => t.Items)
        .FirstOrDefaultAsync(t => t.Id == tokenId && t.TenantId == tenantId, ct);
    if (entity is null) return null;

    entity.IsPaid = isPaid;
    await db.SaveChangesAsync(ct);
    return MapTokenDto(entity);
  }

  private static TokenDto MapTokenDto(TokenEntity t, Guid? stationId = null)
  {
    Dictionary<string, object?> meta;
    try
    {
      meta = JsonSerializer.Deserialize<Dictionary<string, object?>>(t.MetadataJson) ?? [];
    }
    catch (JsonException)
    {
      meta = [];
    }

    var items = t.Items.Select(i => new TokenItemInput(
        null,
        i.ItemName,
        i.Quantity,
        i.UnitPriceMinor,
        i.Notes)).ToArray();

    return new TokenDto(
        t.Id,
        t.TenantId,
        t.QueueId,
        stationId,
        t.TokenCode,
        t.Status,
        t.CustomerName,
        t.CustomerPhoneE164,
        meta,
        items,
        t.TotalMinor,
        t.TotalMinor,
        t.ServiceDate,
        t.CreatedAt,
        t.IsPaid,
        t.CounterId,
        t.CreatedByUserId,
        t.AssignedUserId,
        t.AssignedByUserId,
        t.AssignedByName,
        t.AssignedAt,
        t.IsValidated,
        t.ValidatedAt,
        t.PaymentMethod);
  }

  public async Task ResetSequenceAsync(Guid tenantId, string serviceDate, CancellationToken ct = default)
  {
    var parsedDate = DateOnly.TryParse(serviceDate, out var d)
        ? d
        : DateOnly.FromDateTime(DateTime.UtcNow);

    var seqEntity = await db.TenantTokenSequences
        .FirstOrDefaultAsync(s => s.TenantId == tenantId && s.ServiceDate == parsedDate, ct);

    if (seqEntity is null)
    {
      db.TenantTokenSequences.Add(new TenantTokenSequenceEntity
      {
        TenantId = tenantId,
        ServiceDate = parsedDate,
        LastSequence = 0,
        UpdatedAt = DateTimeOffset.UtcNow
      });
    }
    else
    {
      seqEntity.LastSequence = 0;
      seqEntity.UpdatedAt = DateTimeOffset.UtcNow;
    }

    await db.SaveChangesAsync(ct);
  }

  public async Task<DailyWrapUpDto> UpsertWrapUpAsync(Guid tenantId, DateOnly serviceDate, bool isArchivedForTenant, CancellationToken ct = default)
  {
    var tokens = await db.Tokens.AsNoTracking()
        .Where(t => t.TenantId == tenantId && t.ServiceDate == serviceDate)
        .ToListAsync(ct);

    var total = tokens.Count;
    var completed = tokens.Count(t => t.Status == "DONE");
    var cancelled = tokens.Count(t => t.Status == "CANCELLED");
    var amount = tokens.Where(t => t.Status != "CANCELLED").Sum(t => t.TotalMinor);
    var wrapId = Guid.NewGuid();
    var now = DateTimeOffset.UtcNow;

    await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO daily_wrapups
                (id, tenant_id, service_date, total_tokens, completed_tokens, cancelled_tokens, total_amount_minor, is_archived_for_tenant, wrapped_at)
            VALUES
                ({wrapId}, {tenantId}, {serviceDate}, {total}, {completed}, {cancelled}, {amount}, {isArchivedForTenant}, {now})
            ON CONFLICT (tenant_id, service_date) DO UPDATE SET
                total_tokens = EXCLUDED.total_tokens,
                completed_tokens = EXCLUDED.completed_tokens,
                cancelled_tokens = EXCLUDED.cancelled_tokens,
                total_amount_minor = EXCLUDED.total_amount_minor,
                is_archived_for_tenant = EXCLUDED.is_archived_for_tenant,
                wrapped_at = EXCLUDED.wrapped_at;
            """, ct);

    return new DailyWrapUpDto(tenantId, serviceDate, total, completed, cancelled, amount, isArchivedForTenant, now);
  }

  public async Task<IReadOnlyList<CatalogItemDto>> GetCatalogAsync(Guid tenantId, bool activeOnly = true, CancellationToken ct = default)
  {
    var query = db.TenantCatalogItems.AsNoTracking()
        .Where(x => x.TenantId == tenantId);

    if (activeOnly)
      query = query.Where(x => x.IsActive);

    return await query
        .OrderBy(x => x.SortOrder)
        .ThenBy(x => x.Name)
        .Select(x => new CatalogItemDto(
            x.Id, x.TenantId, x.SkuCode, x.Name, x.Category, x.UnitPriceMinor, x.IsActive, x.SortOrder))
        .ToListAsync(ct);
  }

  public async Task<CatalogItemDto> AddCatalogItemAsync(Guid tenantId, UpsertCatalogItemRequest req, CancellationToken ct = default)
  {
    var entity = new TenantCatalogItemEntity
    {
      Id = Guid.NewGuid(),
      TenantId = tenantId,
      SkuCode = string.IsNullOrWhiteSpace(req.SkuCode) ? null : req.SkuCode.Trim(),
      Name = req.Name.Trim(),
      Category = string.IsNullOrWhiteSpace(req.Category) ? null : req.Category.Trim(),
      UnitPriceMinor = Math.Max(0, req.UnitPriceMinor),
      IsActive = req.IsActive,
      SortOrder = req.SortOrder
    };

    db.TenantCatalogItems.Add(entity);
    await db.SaveChangesAsync(ct);

    return new CatalogItemDto(
        entity.Id, entity.TenantId, entity.SkuCode, entity.Name,
        entity.Category, entity.UnitPriceMinor, entity.IsActive, entity.SortOrder);
  }

  public async Task<CatalogItemDto?> UpdateCatalogItemAsync(
      Guid tenantId,
      Guid itemId,
      UpdateCatalogItemRequest req,
      CancellationToken ct = default)
  {
    var entity = await db.TenantCatalogItems
        .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == itemId, ct);
    if (entity is null) return null;

    entity.Name = req.Name.Trim();
    entity.Category = string.IsNullOrWhiteSpace(req.Category) ? null : req.Category.Trim();
    entity.UnitPriceMinor = Math.Max(0, req.UnitPriceMinor);
    if (req.IsActive.HasValue)
      entity.IsActive = req.IsActive.Value;

    await db.SaveChangesAsync(ct);

    return new CatalogItemDto(
        entity.Id, entity.TenantId, entity.SkuCode, entity.Name,
        entity.Category, entity.UnitPriceMinor, entity.IsActive, entity.SortOrder);
  }

  public async Task<IReadOnlyList<TenantDto>> ListTenantsAsync(
    string? postalCode = null,
    string? city = null,
    string? mode = null,
    bool includeInactive = false,
    CancellationToken ct = default)
  {
    var query = db.Tenants.AsNoTracking();

    if (!includeInactive)
      query = query.Where(t => t.IsActive);

    if (!string.IsNullOrWhiteSpace(postalCode))
    {
      var pin = postalCode.Trim();
      query = query.Where(t => t.PostalCode == pin);
    }

    if (!string.IsNullOrWhiteSpace(city))
    {
      var normalizedCity = city.Trim().ToLower();
      query = query.Where(t => t.City != null && t.City.ToLower() == normalizedCity);
    }

    if (!string.IsNullOrWhiteSpace(mode))
    {
      var normalizedMode = mode.Trim();
      query = query.Where(t => t.Mode == normalizedMode);
    }

    return await query
        .OrderBy(t => t.Name)
        .Select(t => new TenantDto(
            t.Id,
            t.Slug,
            t.Name,
            t.Mode,
            t.Plan,
            t.HandoffTarget,
            t.Locality,
            t.City,
            t.PostalCode,
            t.Latitude,
            t.Longitude,
            db.Queues
                .Where(q => q.TenantId == t.Id)
                .OrderBy(q => q.Id)
                .Select(q => (Guid?)q.Id)
                .FirstOrDefault(),
            t.IsActive,
            t.CreatedAt))
        .ToListAsync(ct);
  }

  public async Task<bool> SetTenantActiveAsync(Guid tenantId, bool isActive, CancellationToken ct = default)
  {
    var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct);
    if (tenant is null) return false;

    tenant.IsActive = isActive;
    await db.SaveChangesAsync(ct);
    return true;
  }

  private static string BuildSlug(string? requestedSlug, string name, Guid tenantId)
  {
    var source = string.IsNullOrWhiteSpace(requestedSlug) ? name : requestedSlug;
    var chars = source
        .ToLowerInvariant()
        .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
        .ToArray();
    var slug = new string(chars).Trim('-');
    while (slug.Contains("--", StringComparison.Ordinal))
      slug = slug.Replace("--", "-", StringComparison.Ordinal);

    if (string.IsNullOrWhiteSpace(slug))
      return tenantId.ToString("N")[..8];

    return $"{(slug.Length > 40 ? slug[..40].Trim('-') : slug)}-{tenantId.ToString("N")[..4]}";
  }

  public async Task<bool> UpdatePlanAsync(Guid tenantId, PlanCode plan, CancellationToken ct = default)
  {
    var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct);
    if (tenant is null) return false;

    var policy = PlanCatalog.For(plan);
    var planCode = plan.ToString().ToUpperInvariant();

    tenant.Plan = planCode;

    var sub = await db.TenantSubscriptions.FirstOrDefaultAsync(s => s.TenantId == tenantId, ct);
    if (sub is not null)
    {
      sub.PlanCode = planCode;
      sub.MaxHistoryDays = policy.MaxHistoryDays;
      sub.CanExportReports = policy.CanExport;
      sub.WhatsAppEnabled = sub.WhatsAppEnabled && policy.WhatsApp;
    }

    await db.SaveChangesAsync(ct);
    return true;
  }
}