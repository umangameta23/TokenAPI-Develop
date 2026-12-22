using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Text.Json;
using System.Text.Json.Serialization;
using TokenFlow.Api.Auth;
using TokenFlow.Api.Contracts;
using TokenFlow.Api.Data;
using TokenFlow.Api.Endpoints;
using TokenFlow.Api.Hubs;
using TokenFlow.Api.Store;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSignalR();
builder.Services.AddSingleton<PortalAuthService>();

var usePostgres = builder.Configuration.GetValue<bool>("Features:UsePostgres");
if (usePostgres)
{
  var connStr = builder.Configuration.GetConnectionString("DefaultConnection")
      ?? throw new InvalidOperationException("Missing DefaultConnection.");

  builder.Services.AddSingleton(_ => new NpgsqlDataSourceBuilder(connStr).Build());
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

// Tenant CRUD, enrollment, status & plan endpoints
app.MapTenantEndpoints();

// ---------------------------------------------------------------------------
// Auth & Role-Based Staff Management
// ---------------------------------------------------------------------------

app.MapPost("/api/auth/login", async (
    LoginRequest req,
    NpgsqlDataSource? dataSource,
    PortalAuthService auth,
    CancellationToken ct) =>
{
  if (dataSource is null)
    return Results.Json(new { message = "Role login requires Postgres (Features:UsePostgres = true)." }, statusCode: 501);

  var normalizedRole = req.Role?.Trim().ToUpperInvariant() ?? "";
  if (!PortalRoles.All.Contains(normalizedRole))
    return Results.BadRequest(new { message = "Unsupported role." });

  if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
    return Results.BadRequest(new { message = "Username and password are required." });

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var cmd = conn.CreateCommand();
  cmd.CommandText = """
        SELECT id, tenant_id, role, username, display_name, password_hash, can_export, is_active
        FROM public.portal_users
        WHERE lower(username) = lower(@username)
          AND upper(role) = @role
        LIMIT 1
        """;
  cmd.Parameters.AddWithValue("username", req.Username.Trim());
  cmd.Parameters.AddWithValue("role", normalizedRole);

  await using var reader = await cmd.ExecuteReaderAsync(ct);
  if (!await reader.ReadAsync(ct))
    return Results.Unauthorized();

  var id = reader.GetGuid(0);
  var tenantId = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
  var role = reader.GetString(2);
  var username = reader.GetString(3);
  var displayName = reader.GetString(4);
  var passwordHash = reader.GetString(5);
  var canExport = reader.GetBoolean(6);
  var isActive = reader.GetBoolean(7);

  if (!isActive || !PortalAuthService.VerifyPassword(req.Password, passwordHash))
    return Results.Unauthorized();

  if (!string.Equals(role, PortalRoles.SuperAdmin, StringComparison.OrdinalIgnoreCase))
  {
    if (tenantId is null)
      return Results.Forbid();
    if (req.TenantId.HasValue && tenantId != req.TenantId.Value)
      return Results.Forbid();
  }

  var expiresAt = DateTimeOffset.UtcNow.AddHours(12);
  var principal = new PortalPrincipal(id, role, tenantId, displayName, canExport, expiresAt);
  var token = auth.IssueToken(principal);

  return Results.Ok(new AuthSessionResponse(
      token, role, tenantId, displayName, canExport, expiresAt));
});

app.MapGet("/api/auth/me", (HttpContext ctx, PortalAuthService auth) =>
{
  if (!TryAuthorize(ctx, auth, out var principal))
    return Results.Unauthorized();

  return Results.Ok(new
  {
    principal.UserId,
    principal.Role,
    principal.TenantId,
    principal.DisplayName,
    principal.CanExport,
    principal.ExpiresAt
  });
});

// List staff accounts for a tenant (Super Admin or Tenant Admin)
app.MapGet("/api/tenants/{tenantId:guid}/staff", async (
    Guid tenantId,
    HttpContext ctx,
    NpgsqlDataSource? dataSource,
    PortalAuthService auth,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin))
    return Results.Unauthorized();

  if (dataSource is null)
    return Results.Ok(Array.Empty<StaffMemberDto>());

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var cmd = conn.CreateCommand();
  cmd.CommandText = """
        SELECT id, tenant_id, display_name, username, role, can_export, is_active
        FROM public.portal_users
        WHERE tenant_id = @tenantId
          AND role IN ('FRONT_DESK', 'FULFILLMENT')
        ORDER BY role, display_name
        """;
  cmd.Parameters.AddWithValue("tenantId", tenantId);

  var list = new List<StaffMemberDto>();
  await using var r = await cmd.ExecuteReaderAsync(ct);
  while (await r.ReadAsync(ct))
  {
    list.Add(new StaffMemberDto(
        r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3),
        r.GetString(4), r.GetBoolean(5), r.GetBoolean(6)));
  }

  return Results.Ok(list);
});

// Create or update one of the 2 tenant member logins (FRONT_DESK or FULFILLMENT)
app.MapPost("/api/tenants/{tenantId:guid}/staff", async (
    Guid tenantId,
    UpsertStaffRequest req,
    HttpContext ctx,
    NpgsqlDataSource? dataSource,
    PortalAuthService auth,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin))
    return Results.Unauthorized();

  if (dataSource is null)
    return Results.Json(new { message = "Staff management requires Postgres." }, statusCode: 501);

  var normalizedRole = req.Role?.Trim().ToUpperInvariant() ?? "";
  if (!PortalRoles.TenantStaff.Contains(normalizedRole))
    return Results.BadRequest(new { message = "Staff role must be FRONT_DESK or FULFILLMENT." });

  if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Username) || req.Password.Length < 4)
    return Results.BadRequest(new { message = "Name, username, and password (min 4 chars) are required." });

  var staffId = Guid.NewGuid();
  var passwordHash = PortalAuthService.HashPassword(req.Password);

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var cmd = conn.CreateCommand();
  cmd.CommandText = """
        INSERT INTO public.portal_users
            (id, tenant_id, role, username, display_name, password_hash, can_export, is_active)
        VALUES
            (@id, @tenantId, @role, @username, @name, @hash, false, @isActive)
        ON CONFLICT (username) DO UPDATE SET
            tenant_id = EXCLUDED.tenant_id,
            role = EXCLUDED.role,
            display_name = EXCLUDED.display_name,
            password_hash = EXCLUDED.password_hash,
            is_active = EXCLUDED.is_active
        RETURNING id, tenant_id, display_name, username, role, can_export, is_active
        """;
  cmd.Parameters.AddWithValue("id", staffId);
  cmd.Parameters.AddWithValue("tenantId", tenantId);
  cmd.Parameters.AddWithValue("role", normalizedRole);
  cmd.Parameters.AddWithValue("username", req.Username.Trim());
  cmd.Parameters.AddWithValue("name", req.Name.Trim());
  cmd.Parameters.AddWithValue("hash", passwordHash);
  cmd.Parameters.AddWithValue("isActive", req.IsActive);

  await using var r = await cmd.ExecuteReaderAsync(ct);
  await r.ReadAsync(ct);

  return Results.Ok(new StaffMemberDto(
      r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3),
      r.GetString(4), r.GetBoolean(5), r.GetBoolean(6)));
});

// Deactivate/remove a staff login
app.MapDelete("/api/tenants/{tenantId:guid}/staff/{staffId:guid}", async (
    Guid tenantId,
    Guid staffId,
    HttpContext ctx,
    NpgsqlDataSource? dataSource,
    PortalAuthService auth,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin))
    return Results.Unauthorized();

  if (dataSource is null)
    return Results.Json(new { message = "Staff management requires Postgres." }, statusCode: 501);

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var cmd = conn.CreateCommand();
  cmd.CommandText = """
        DELETE FROM public.portal_users
        WHERE id = @staffId AND tenant_id = @tenantId
        """;
  cmd.Parameters.AddWithValue("staffId", staffId);
  cmd.Parameters.AddWithValue("tenantId", tenantId);

  var affected = await cmd.ExecuteNonQueryAsync(ct);
  return affected == 0 ? Results.NotFound() : Results.NoContent();
});

// ---------------------------------------------------------------------------
// Subscriptions, Catalog & Tokens
// ---------------------------------------------------------------------------

app.MapGet("/api/tenants/{tenantId:guid}/subscription", async (Guid tenantId, ITokenStore store, CancellationToken ct) =>
{
  var sub = await store.GetSubscriptionAsync(tenantId, ct);
  return sub is null ? Results.NotFound() : Results.Ok(sub);
});

app.MapGet("/api/tenants/{tenantId:guid}/tokens", async (Guid tenantId, ITokenStore store, CancellationToken ct) =>
    Results.Ok(await store.GetTokensAsync(tenantId, ct)));

// Issue token (public zero-login QR flow)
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

// Station action: IN_PREP / CALL / SERVING / DONE / CANCELLED
app.MapPatch("/api/tenants/{tenantId:guid}/tokens/{tokenId:guid}/status", async (
    Guid tenantId,
    Guid tokenId,
    UpdateTokenStatusRequest req,
    HttpContext ctx,
    PortalAuthService auth,
    ITokenStore store,
    IHubContext<TokenHub> hub,
    CancellationToken ct) =>
{
  if (ctx.Request.Headers.Authorization.Count > 0 &&
      !TryAuthorize(ctx, auth, out _, tenantId,
          PortalRoles.SuperAdmin, PortalRoles.TenantAdmin, PortalRoles.FrontDesk, PortalRoles.Fulfillment))
    return Results.Unauthorized();

  var updated = await store.UpdateStatusAsync(tenantId, tokenId, req, ct);
  if (updated is null) return Results.NotFound();

  await hub.Clients.Group($"tenant:{tenantId}").SendAsync("TokenUpdated", updated, ct);
  return Results.Ok(updated);
});

// Counter validation + optional offline payment confirmation
app.MapPost("/api/tenants/{tenantId:guid}/tokens/{tokenId:guid}/validate", async (
    Guid tenantId,
    Guid tokenId,
    ValidateTokenRequest req,
    HttpContext ctx,
    NpgsqlDataSource? dataSource,
    PortalAuthService auth,
    IHubContext<TokenHub> hubContext,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, tenantId,
      PortalRoles.SuperAdmin, PortalRoles.TenantAdmin, PortalRoles.FrontDesk))
    return Results.Unauthorized();

  if (dataSource is null)
    return Results.Json(new { message = "Token validation requires Postgres." }, statusCode: 501);

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var cmd = conn.CreateCommand();
  cmd.CommandText = """
        UPDATE public.tokens
        SET is_validated = @isValidated,
            validated_at = CASE WHEN @isValidated THEN now() ELSE NULL END,
            is_paid = COALESCE(@markPaid, is_paid),
            payment_method = COALESCE(@paymentMethod, payment_method)
        WHERE id = @tokenId AND tenant_id = @tenantId
        RETURNING id, tenant_id, token_code, status, is_paid, is_validated, validated_at, payment_method, total_minor, service_date
        """;
  cmd.Parameters.AddWithValue("isValidated", req.IsValidated);
  cmd.Parameters.AddWithValue("markPaid", (object?)req.MarkPaid ?? DBNull.Value);
  cmd.Parameters.AddWithValue("paymentMethod", (object?)req.PaymentMethod ?? DBNull.Value);
  cmd.Parameters.AddWithValue("tokenId", tokenId);
  cmd.Parameters.AddWithValue("tenantId", tenantId);

  await using var r = await cmd.ExecuteReaderAsync(ct);
  if (!await r.ReadAsync(ct)) return Results.NotFound();

  var payload = new
  {
    Id = r.GetGuid(0),
    TenantId = r.GetGuid(1),
    TokenCode = r.GetString(2),
    Status = r.GetString(3),
    IsPaid = r.GetBoolean(4),
    IsValidated = r.GetBoolean(5),
    ValidatedAt = r.IsDBNull(6) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(6),
    PaymentMethod = r.IsDBNull(7) ? null : r.GetString(7),
    TotalMinor = r.GetInt64(8),
    ServiceDate = r.GetString(9)
  };

  await hubContext.Clients.Group($"tenant:{tenantId}").SendAsync("TokenUpdated", payload, ct);
  return Results.Ok(payload);
});

app.MapPatch("/api/tenants/{tenantId:guid}/tokens/{tokenId:guid}/payment", async (
    Guid tenantId,
    Guid tokenId,
    SetTokenPaymentRequest request,
    HttpContext ctx,
    PortalAuthService auth,
    ITokenStore store,
    IHubContext<TokenHub> hubContext,
    CancellationToken ct) =>
{
  if (ctx.Request.Headers.Authorization.Count > 0 &&
      !TryAuthorize(ctx, auth, out _, tenantId,
          PortalRoles.SuperAdmin, PortalRoles.TenantAdmin, PortalRoles.FrontDesk))
    return Results.Unauthorized();

  var updated = await store.SetTokenPaymentAsync(tenantId, tokenId, request.IsPaid, ct);
  if (updated is null) return Results.NotFound();

  await hubContext.Clients.Group($"tenant:{tenantId}").SendAsync("TokenUpdated", updated, ct);
  return Results.Ok(updated);
});

app.MapPost("/api/tenants/{tenantId:guid}/tokens/reset", async (
    Guid tenantId,
    ResetTokenSequenceRequest? request,
    HttpContext ctx,
    PortalAuthService auth,
    ITokenStore store,
    IHubContext<TokenHub> hubContext,
    CancellationToken ct) =>
{
  if (ctx.Request.Headers.Authorization.Count > 0 &&
      !TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin))
    return Results.Unauthorized();

  var serviceDate = string.IsNullOrWhiteSpace(request?.ServiceDate)
      ? DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd")
      : request.ServiceDate;

  await store.ResetSequenceAsync(tenantId, serviceDate, ct);
  await hubContext.Clients.Group($"tenant:{tenantId}")
      .SendAsync("TokenSequenceReset", new { tenantId, serviceDate, nextSequence = 1 }, ct);

  return Results.Ok(new { tenantId, serviceDate, nextSequence = 1 });
});

app.MapGet("/api/tenants/{tenantId:guid}/catalog", async (
    Guid tenantId,
    bool activeOnly,
    ITokenStore store,
    CancellationToken ct) =>
{
  var items = await store.GetCatalogAsync(tenantId, activeOnly, ct);
  return Results.Ok(items);
});

app.MapPost("/api/tenants/{tenantId:guid}/catalog", async (
    Guid tenantId,
    UpsertCatalogItemRequest req,
    HttpContext ctx,
    PortalAuthService auth,
    ITokenStore store,
    CancellationToken ct) =>
{
  if (ctx.Request.Headers.Authorization.Count > 0 &&
      !TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin))
    return Results.Unauthorized();

  if (string.IsNullOrWhiteSpace(req.Name))
    return Results.BadRequest(new { error = "Name is required." });

  var created = await store.AddCatalogItemAsync(tenantId, req, ct);
  return Results.Created($"/api/tenants/{tenantId}/catalog/{created.Id}", created);
});

// End-of-day wrap-up: archives row-format export (if CanExport) & optionally purges customer tokens
app.MapPost("/api/tenants/{tenantId:guid}/wrap-up", async (
    Guid tenantId,
    WrapUpRequest? req,
    HttpContext ctx,
    PortalAuthService auth,
    ITokenStore store,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (ctx.Request.Headers.Authorization.Count > 0 &&
      !TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin))
    return Results.Unauthorized();

  var sub = await store.GetSubscriptionAsync(tenantId, ct);
  if (sub is null) return Results.NotFound("Tenant not found.");

  var serviceDateStr = string.IsNullOrWhiteSpace(req?.ServiceDate)
      ? DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd")
      : req.ServiceDate;

  if (!DateOnly.TryParse(serviceDateStr, out var date))
    return Results.BadRequest(new { message = "Invalid serviceDate format; expected yyyy-MM-dd." });

  var canArchive = sub.Status == SubscriptionStatus.Active && sub.MaxHistoryDays > 1;
  var archived = canArchive;

  var wrapup = await store.UpsertWrapUpAsync(tenantId, date, archived, ct);

  var purged = false;
  var canExport = true;

  if (dataSource is not null)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    await using (var checkCmd = conn.CreateCommand())
    {
      checkCmd.Transaction = tx;
      checkCmd.CommandText = "SELECT COALESCE(can_export, true) FROM public.tenants WHERE id = @tenantId";
      checkCmd.Parameters.AddWithValue("tenantId", tenantId);
      var val = await checkCmd.ExecuteScalarAsync(ct);
      if (val is not null)
        canExport = Convert.ToBoolean(val);
    }

    var exportJson = (canExport && req?.ExportRows is not null)
        ? JsonSerializer.Serialize(req.ExportRows)
        : null;

    purged = canExport && (req?.PurgeCustomerData ?? false);

    await using (var upCmd = conn.CreateCommand())
    {
      upCmd.Transaction = tx;
      upCmd.CommandText = """
                UPDATE public.daily_wrapups
                SET export_rows_json = COALESCE(@exportJson::jsonb, export_rows_json),
                    purged_customer_data = purged_customer_data OR @purged,
                    wrapped_at = now()
                WHERE tenant_id = @tenantId AND service_date = @serviceDate
                """;
      upCmd.Parameters.AddWithValue("tenantId", tenantId);
      upCmd.Parameters.AddWithValue("serviceDate", serviceDateStr);
      upCmd.Parameters.AddWithValue("exportJson", (object?)exportJson ?? DBNull.Value);
      upCmd.Parameters.AddWithValue("purged", purged);
      await upCmd.ExecuteNonQueryAsync(ct);
    }

    if (purged)
    {
      await using var delItems = conn.CreateCommand();
      delItems.Transaction = tx;
      delItems.CommandText = """
                DELETE FROM public.token_items
                WHERE token_id IN (
                    SELECT id FROM public.tokens
                    WHERE tenant_id = @tenantId AND service_date = @serviceDate
                )
                """;
      delItems.Parameters.AddWithValue("tenantId", tenantId);
      delItems.Parameters.AddWithValue("serviceDate", serviceDateStr);
      await delItems.ExecuteNonQueryAsync(ct);

      await using var delTokens = conn.CreateCommand();
      delTokens.Transaction = tx;
      delTokens.CommandText = """
                DELETE FROM public.tokens
                WHERE tenant_id = @tenantId AND service_date = @serviceDate
                """;
      delTokens.Parameters.AddWithValue("tenantId", tenantId);
      delTokens.Parameters.AddWithValue("serviceDate", serviceDateStr);
      await delTokens.ExecuteNonQueryAsync(ct);
    }

    await tx.CommitAsync(ct);
  }

  return Results.Ok(new
  {
    WrapUp = wrapup,
    ArchivedForTenant = archived,
    CanExport = canExport,
    PurgedCustomerData = purged,
    UpgradePrompt = archived ? null : "Free plan shows today's summary only. Upgrade to Basic/Pro to archive & export history."
  });
});

app.MapPost("/api/auth/register-super-admin", async (
    RegisterSuperAdminRequest req,
    IConfiguration config,
    NpgsqlDataSource? dataSource,
    PortalAuthService auth,
    CancellationToken ct) =>
{
  if (dataSource is null)
    return Results.Json(new { message = "Super Admin registration requires Postgres." }, statusCode: 501);

  if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
    return Results.BadRequest(new { message = "Username and password are required." });

  if (req.Password.Trim().Length < 6)
    return Results.BadRequest(new { message = "Password must be at least 6 characters." });

  // Optional bootstrap key check when configured
  var expectedBootstrapKey = config["Auth:BootstrapKey"]
      ?? Environment.GetEnvironmentVariable("TOKENFLOW_BOOTSTRAP_KEY");
  if (!string.IsNullOrWhiteSpace(expectedBootstrapKey) &&
      !string.Equals(req.BootstrapKey, expectedBootstrapKey, StringComparison.Ordinal))
  {
    return Results.Unauthorized();
  }

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var tx = await conn.BeginTransactionAsync(ct);

  // Block open registration once a Super Admin exists
  await using (var checkCmd = conn.CreateCommand())
  {
    checkCmd.Transaction = tx;
    checkCmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM public.portal_users
                WHERE upper(role) = 'SUPER_ADMIN' AND is_active = true
            )
            """;
    var exists = Convert.ToBoolean(await checkCmd.ExecuteScalarAsync(ct));
    if (exists)
      return Results.Conflict(new { message = "Super Admin already exists. Use /api/auth/login." });
  }

  var userId = Guid.NewGuid();
  var displayName = string.IsNullOrWhiteSpace(req.DisplayName) ? req.Username.Trim() : req.DisplayName.Trim();
  var passwordHash = PortalAuthService.HashPassword(req.Password);

  await using (var insertCmd = conn.CreateCommand())
  {
    insertCmd.Transaction = tx;
    insertCmd.CommandText = """
            INSERT INTO public.portal_users
                (id, tenant_id, role, username, display_name, password_hash, can_export, is_active)
            VALUES
                (@id, NULL, 'SUPER_ADMIN', @username, @displayName, @hash, true, true)
            """;
    insertCmd.Parameters.AddWithValue("id", userId);
    insertCmd.Parameters.AddWithValue("username", req.Username.Trim());
    insertCmd.Parameters.AddWithValue("displayName", displayName);
    insertCmd.Parameters.AddWithValue("hash", passwordHash);
    await insertCmd.ExecuteNonQueryAsync(ct);
  }

  await tx.CommitAsync(ct);

  var expiresAt = DateTimeOffset.UtcNow.AddHours(12);
  var principal = new PortalPrincipal(userId, PortalRoles.SuperAdmin, null, displayName, true, expiresAt);
  var token = auth.IssueToken(principal);

  return Results.Created("/api/auth/me", new AuthSessionResponse(
      token, PortalRoles.SuperAdmin, null, displayName, true, expiresAt));
});

app.Run();

static bool TryAuthorize(
    HttpContext ctx,
    PortalAuthService auth,
    out PortalPrincipal principal,
    Guid? requiredTenantId = null,
    params string[] allowedRoles)
{
  principal = null!;
  var header = ctx.Request.Headers.Authorization.FirstOrDefault();
  if (!auth.TryParseToken(header, out var parsed) || parsed is null)
    return false;

  if (allowedRoles.Length > 0 &&
      !allowedRoles.Any(r => string.Equals(r, parsed.Role, StringComparison.OrdinalIgnoreCase)))
    return false;

  if (requiredTenantId.HasValue &&
      !string.Equals(parsed.Role, PortalRoles.SuperAdmin, StringComparison.OrdinalIgnoreCase) &&
      parsed.TenantId != requiredTenantId.Value)
    return false;

  principal = parsed;
  return true;
}