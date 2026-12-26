using TokenFlow.Api.Contracts;
using TokenFlow.Api.Data;
using static TokenFlow.Api.Contracts.TenantContract;

namespace TokenFlow.Api.Store;

public interface ITokenStore
{

  Task<CatalogItemDto?> UpdateCatalogItemAsync(
    Guid tenantId,
    Guid itemId,
    UpdateCatalogItemRequest req,
    CancellationToken ct = default);
  Task<EnrollTenantResponse> EnrollTenantAsync(EnrollTenantRequest req, CancellationToken ct = default);
  Task<SubscriptionDto?> GetSubscriptionAsync(Guid tenantId, CancellationToken ct = default);
  Task<QueueRecord?> GetQueueAsync(Guid tenantId, Guid queueId, CancellationToken ct = default);
  Task<TokenDto> CreateTokenAsync(QueueRecord queue, CreateTokenRequest req, CancellationToken ct = default);
  Task<IReadOnlyList<TokenDto>> GetTokensAsync(Guid tenantId, CancellationToken ct = default);
  Task<TokenDto?> UpdateStatusAsync(Guid tenantId, Guid tokenId, UpdateTokenStatusRequest req, CancellationToken ct = default);
  Task<DailyWrapUpDto> UpsertWrapUpAsync(Guid tenantId, DateOnly serviceDate, bool isArchivedForTenant, CancellationToken ct = default);
  Task<IReadOnlyList<CatalogItemDto>> GetCatalogAsync(Guid tenantId, bool activeOnly = true, CancellationToken ct = default);
  Task<CatalogItemDto> AddCatalogItemAsync(Guid tenantId, UpsertCatalogItemRequest req, CancellationToken ct = default);
  Task<IReadOnlyList<TenantDto>> ListTenantsAsync(
    string? postalCode = null,
    string? city = null,
    string? mode = null,
    bool includeInactive = false,
    CancellationToken ct = default);
  Task<bool> SetTenantActiveAsync(Guid tenantId, bool isActive, CancellationToken ct = default);
  Task<bool> UpdatePlanAsync(Guid tenantId, PlanCode plan, CancellationToken ct);

  Task<TokenDto?> SetTokenPaymentAsync(
    Guid tenantId,
    Guid tokenId,
    bool isPaid,
    CancellationToken ct = default);

  Task ResetSequenceAsync(
      Guid tenantId,
      string serviceDate,
      CancellationToken ct = default);

}
