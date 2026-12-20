using TokenFlow.Api.Contracts;
using TokenFlow.Api.Data;
using static TokenFlow.Api.Contracts.TenantContract;

namespace TokenFlow.Api.Store;

public static class TenantMapping
{
  public static string ToWireMode(this BusinessMode mode) =>
      mode == BusinessMode.OrderQueue ? "order_queue" : "queue_only";

  public static TenantEntity ToEntity(
      this EnrollTenantRequest req,
      Guid tenantId,
      string slug) =>
      new()
      {
        Id = tenantId,
        Slug = slug,
        Name = req.Name.Trim(),
        BusinessMode = req.Mode.ToWireMode(),
        Plan = req.Plan.ToString().ToUpperInvariant(),
        HandoffTarget = string.IsNullOrWhiteSpace(req.HandoffTarget)
              ? (req.Mode == BusinessMode.OrderQueue ? "Kitchen KDS" : "Doctor Cabin")
              : req.HandoffTarget.Trim(),
        Locality = req.Locality?.Trim(),
        City = req.City?.Trim(),
        PostalCode = req.PostalCode?.Trim(),
        Latitude = req.Latitude,
        Longitude = req.Longitude,
        CurrencyCode = "INR",
        IsActive = true,
        CreatedAt = DateTimeOffset.UtcNow
      };

  public static TenantDto ToDto(this TenantEntity entity, Guid? defaultQueueId = null) =>
      new(
          entity.Id,
          entity.Slug,
          entity.Name,
          entity.BusinessMode,
          entity.Plan,
          entity.HandoffTarget,
          entity.Locality,
          entity.City,
          entity.PostalCode,
          entity.Latitude,
          entity.Longitude,
          defaultQueueId,
          entity.IsActive,
          entity.CreatedAt);


  public static string BuildSlug(string? requestedSlug, string name, Guid fallbackId)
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
      return fallbackId.ToString("N")[..8];

    return slug.Length > 48 ? slug[..48].Trim('-') : slug;
  }
}
