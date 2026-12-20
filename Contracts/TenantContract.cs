namespace TokenFlow.Api.Contracts
{
  public class TenantContract
  {
    public sealed record TenantDto(
    Guid Id,
    string Slug,
    string Name,
    string Mode,                // "queue_only" | "order_queue"
    string Plan,                // "FREE" | "BASIC" | "PRO"
    string? HandoffTarget,      // e.g. "Dr. Rao • Cabin 2" or "Kitchen KDS"
    string? Locality,
    string? City,
    string? PostalCode,
    double? Latitude,
    double? Longitude,
    Guid? DefaultQueueId,
    bool IsActive,
    DateTimeOffset CreatedAt);

  }
}
