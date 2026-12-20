using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Serialization;
using TokenFlow.Api.Contracts;
using TokenFlow.Api.Data;
using TokenFlow.Api.Hubs;
using TokenFlow.Api.Store;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSignalR();

var usePostgres = builder.Configuration.GetValue<bool>("Features:UsePostgres");
if (usePostgres)
{
  var connStr = builder.Configuration.GetConnectionString("DefaultConnection")
      ?? throw new InvalidOperationException("Missing DefaultConnection.");
  builder.Services.AddDbContext<TokenFlowDbContext>(opt => opt.UseNpgsql(connStr));
  builder.Services.AddScoped<ITokenStore, PostgresTokenStore>();
}
else
{
  builder.Services.AddSingleton<ITokenStore, InMemoryTokenStore>();
}

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173", "http://localhost:3000"];

builder.Services.AddCors(opt => opt.AddDefaultPolicy(p =>
    p.WithOrigins(allowedOrigins)
     .AllowAnyHeader()
     .AllowAnyMethod()
     .AllowCredentials()));

builder.Services.ConfigureHttpJsonOptions(options =>
{
  options.SerializerOptions.Converters.Add(new BusinessModeJsonConverter());
  options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
  app.UseSwagger();
  app.UseSwaggerUI();
}

app.UseCors();
app.MapHub<TokenHub>("/hubs/tokens");

app.MapGet("/health", () => Results.Ok(new { status = "ok", utc = DateTimeOffset.UtcNow }));

// Super Admin: enroll a new clinic / restaurant / salon
app.MapPost("/api/admin/tenants", async (EnrollTenantRequest req, ITokenStore store, CancellationToken ct) =>
{
  if (string.IsNullOrWhiteSpace(req.Name))
    return Results.BadRequest(new { error = "Name is required." });

  var created = await store.EnrollTenantAsync(req, ct);
  return Results.Created($"/api/tenants/{created.TenantId}/subscription", created);
});

app.MapGet("/api/tenants/{tenantId:guid}/subscription", async (Guid tenantId, ITokenStore store, CancellationToken ct) =>
{
  var sub = await store.GetSubscriptionAsync(tenantId, ct);
  return sub is null ? Results.NotFound() : Results.Ok(sub);
});

app.MapGet("/api/tenants/{tenantId:guid}/tokens", async (Guid tenantId, ITokenStore store, CancellationToken ct) =>
    Results.Ok(await store.GetTokensAsync(tenantId, ct)));

// Issue token (supports dynamic metadata + structured order items)
app.MapPost("/api/queues/{queueId:guid}/tokens", async (
    Guid queueId,
    CreateTokenRequest req,
    ITokenStore store,
    IHubContext<TokenHub> hub,
    CancellationToken ct) =>
{
  var queue = await store.GetQueueAsync(req.TenantId, queueId, ct);
  if (queue is null) return Results.NotFound("Queue not found.");

  var token = await store.CreateTokenAsync(queue, req, ct);
  await hub.Clients.Group($"tenant:{req.TenantId}").SendAsync("TokenCreated", token, ct);

  return Results.Created($"/api/tokens/{token.Id}", token);
});

// Station action: CALL / SERVING / DONE / CANCELLED
app.MapPatch("/api/tenants/{tenantId:guid}/tokens/{tokenId:guid}/status", async (
    Guid tenantId,
    Guid tokenId,
    UpdateTokenStatusRequest req,
    ITokenStore store,
    IHubContext<TokenHub> hub,
    CancellationToken ct) =>
{
  var updated = await store.UpdateStatusAsync(tenantId, tokenId, req, ct);
  if (updated is null) return Results.NotFound();

  await hub.Clients.Group($"tenant:{tenantId}").SendAsync("TokenUpdated", updated, ct);
  return Results.Ok(updated);
});

// End-of-day wrap-up gated by subscription plan
app.MapPost("/api/tenants/{tenantId:guid}/wrap-up", async (
    Guid tenantId,
    WrapUpRequest? req,
    ITokenStore store,
    CancellationToken ct) =>
{
  var sub = await store.GetSubscriptionAsync(tenantId, ct);
  if (sub is null) return Results.NotFound("Tenant not found.");

  var date = req?.ServiceDate ?? DateOnly.FromDateTime(DateTime.UtcNow);
  var canArchive = sub.Status == SubscriptionStatus.Active && sub.MaxHistoryDays > 1;
  var archived = (req?.SaveToHistory ?? true) && canArchive;

  var wrapup = await store.UpsertWrapUpAsync(tenantId, date, archived, ct);
  return Results.Ok(new WrapUpResponse(
      WrapUp: wrapup,
      ArchivedForTenant: archived,
      UpgradePrompt: archived ? null : "Free plan shows today's summary only. Upgrade to Basic/Pro to archive & export history."
  ));
});

// Tenant Admin / Customer QR: fetch dynamic catalog (visit types or SKUs)
app.MapGet("/api/tenants/{tenantId:guid}/catalog", async (
    Guid tenantId,
    bool activeOnly,
    ITokenStore store,
    CancellationToken ct) =>
{
  var items = await store.GetCatalogAsync(tenantId, activeOnly, ct);
  return Results.Ok(items);
});

// Tenant Admin: add a visit type (0 price) or SKU/product (price in paise)
app.MapPost("/api/tenants/{tenantId:guid}/catalog", async (
    Guid tenantId,
    UpsertCatalogItemRequest req,
    ITokenStore store,
    CancellationToken ct) =>
{
  if (string.IsNullOrWhiteSpace(req.Name))
    return Results.BadRequest(new { error = "Name is required." });

  var created = await store.AddCatalogItemAsync(tenantId, req, ct);
  return Results.Created($"/api/tenants/{tenantId}/catalog/{created.Id}", created);
});

app.MapGet("/api/tenants", async (
    string? postalCode,
    string? city,
    string? mode,
    bool includeInactive,
    ITokenStore store,
    CancellationToken ct) =>
{
  var tenants = await store.ListTenantsAsync(postalCode, city, mode, includeInactive, ct);
  return Results.Ok(tenants);
});

// Soft delete (hides from default GET /api/tenants?postalCode=411057)
app.MapDelete("/api/tenants/{tenantId:guid}", async (
    Guid tenantId,
    ITokenStore store,
    CancellationToken ct) =>
{
  var ok = await store.SetTenantActiveAsync(tenantId, false, ct);
  return ok ? Results.NoContent() : Results.NotFound();
});

// Optional restore
app.MapPatch("/api/tenants/{tenantId:guid}/active", async (
    Guid tenantId,
    bool isActive,
    ITokenStore store,
    CancellationToken ct) =>
{
  var ok = await store.SetTenantActiveAsync(tenantId, isActive, ct);
  return ok ? Results.NoContent() : Results.NotFound();
});

app.Run();
