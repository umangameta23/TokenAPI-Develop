using TokenFlow.Api.Contracts;
using TokenFlow.Api.Store;

namespace TokenFlow.Api.Endpoints;

public static class TenantEndpoints
{
  public static IEndpointRouteBuilder MapTenantEndpoints(this IEndpointRouteBuilder app)
  {
    var group = app.MapGroup("/api/tenants");

    // Single GET route for both Super Admin and Customer discovery
    group.MapGet("/", async (
        bool includeInactive,
        double? lat,
        double? lng,
        string? postalCode,
        string? city,
        string? locality,
        ITokenStore store,
        CancellationToken ct) =>
    {
      _ = lat;
      _ = lng;
      var tenants = await store.ListTenantsAsync(postalCode, city, locality, includeInactive, ct);
      return Results.Ok(tenants);
    });

    group.MapPost("/", async (
        EnrollTenantRequest request,
        ITokenStore store,
        CancellationToken ct) =>
    {
      if (string.IsNullOrWhiteSpace(request.Name))
        return Results.BadRequest("Tenant name is required.");

      var created = await store.EnrollTenantAsync(request, ct);
      return Results.Created($"/api/tenants/{created.TenantId}", created);
    });

    group.MapPatch("/{tenantId:guid}/status", async (
        Guid tenantId,
        SetTenantStatusRequest request,
        ITokenStore store,
        CancellationToken ct) =>
    {
      var updated = await store.SetTenantActiveAsync(tenantId, request.IsActive, ct);
      return updated ? Results.Ok(new { tenantId, isActive = request.IsActive }) : Results.NotFound();
    });

    group.MapPatch("/{tenantId:guid}/plan", async (
    Guid tenantId,
    UpdateTenantPlanRequest request,
    ITokenStore store,
    CancellationToken ct) =>
{
  var normalized = request.Plan?.Trim().ToLowerInvariant() switch
  {
    "free" => PlanCode.Free,
    "basic" or "starter" => PlanCode.Basic,
    "pro" or "enterprise" => PlanCode.Pro,
    _ => (PlanCode?)null
  };

  if (normalized is null)
    return Results.BadRequest(new { error = $"Invalid plan '{request.Plan}'. Use Free, Basic, or Pro." });

  var updated = await store.UpdatePlanAsync(tenantId, normalized.Value, ct);
  return updated ? Results.Ok(new { tenantId, plan = normalized.Value }) : Results.NotFound();
});

    return app;
  }
}