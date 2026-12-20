namespace TokenFlow.Api.Contracts
{
  public sealed record CatalogItemDto(
     Guid Id,
     Guid TenantId,
     string? SkuCode,
     string Name,
     string? Category,
     long UnitPriceMinor,
     bool IsActive,
     int SortOrder);

  public sealed record UpsertCatalogItemRequest(
      string? SkuCode,
      string Name,
      string? Category,
      long UnitPriceMinor = 0,
      bool IsActive = true,
      int SortOrder = 0);
}
