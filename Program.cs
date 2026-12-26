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
// Super Admin Tenant Edit (metadata + optional admin contact/login ID)
// ---------------------------------------------------------------------------

app.MapPut("/api/tenants/{id:guid}", async (
    Guid id,
    UpdateTenantRequest req,
    HttpContext ctx,
    PortalAuthService auth,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, null, PortalRoles.SuperAdmin))
    return Results.Unauthorized();
  if (dataSource is null)
    return Results.Json(new { message = "Tenant update requires Postgres." }, statusCode: 501);

  if (string.IsNullOrWhiteSpace(req.Name))
    return Results.BadRequest(new { message = "Name is required." });

  var trimmedName = req.Name.Trim();
  var trimmedBillingName = string.IsNullOrWhiteSpace(req.BillingName) ? trimmedName : req.BillingName.Trim();
  var trimmedCity = string.IsNullOrWhiteSpace(req.City) ? null : req.City.Trim();
  var trimmedPostalCode = string.IsNullOrWhiteSpace(req.PostalCode) ? null : req.PostalCode.Trim();
  var trimmedHandoff = string.IsNullOrWhiteSpace(req.HandoffTarget) ? null : req.HandoffTarget.Trim();
  var trimmedAdminEmail = string.IsNullOrWhiteSpace(req.AdminEmail) ? null : req.AdminEmail.Trim().ToLowerInvariant();
  var trimmedAdminMobile = string.IsNullOrWhiteSpace(req.AdminMobile) ? null : req.AdminMobile.Trim();
  var trimmedAdminUsername = string.IsNullOrWhiteSpace(req.AdminUsername) ? null : req.AdminUsername.Trim();

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var tx = await conn.BeginTransactionAsync(ct);

  var updated = false;
  await using (var cmd = conn.CreateCommand())
  {
    cmd.Transaction = tx;
    cmd.CommandText = """
            UPDATE public.tenants
            SET name = @name,
                billing_name = @billingName,
                city = @city,
                postal_code = @postalCode,
                handoff_target = COALESCE(@handoffTarget, handoff_target),
                admin_email = COALESCE(@adminEmail, admin_email),
                admin_mobile = COALESCE(@adminMobile, admin_mobile)
            WHERE id = @id
            """;
    cmd.Parameters.AddWithValue("id", id);
    cmd.Parameters.AddWithValue("name", trimmedName);
    cmd.Parameters.AddWithValue("billingName", trimmedBillingName);
    cmd.Parameters.AddWithValue("city", (object?)trimmedCity ?? DBNull.Value);
    cmd.Parameters.AddWithValue("postalCode", (object?)trimmedPostalCode ?? DBNull.Value);
    cmd.Parameters.AddWithValue("handoffTarget", (object?)trimmedHandoff ?? DBNull.Value);
    cmd.Parameters.AddWithValue("adminEmail", (object?)trimmedAdminEmail ?? DBNull.Value);
    cmd.Parameters.AddWithValue("adminMobile", (object?)trimmedAdminMobile ?? DBNull.Value);

    try
    {
      updated = await cmd.ExecuteNonQueryAsync(ct) > 0;
    }
    catch (PostgresException)
    {
      // Fallback if billing_name/admin_email/admin_mobile columns are not yet migrated
      await using var fallbackCmd = conn.CreateCommand();
      fallbackCmd.Transaction = tx;
      fallbackCmd.CommandText = """
              UPDATE public.tenants
              SET name = @name,
                  city = @city,
                  postal_code = @postalCode,
                  handoff_target = COALESCE(@handoffTarget, handoff_target)
              WHERE id = @id
              """;
      fallbackCmd.Parameters.AddWithValue("id", id);
      fallbackCmd.Parameters.AddWithValue("name", trimmedName);
      fallbackCmd.Parameters.AddWithValue("city", (object?)trimmedCity ?? DBNull.Value);
      fallbackCmd.Parameters.AddWithValue("postalCode", (object?)trimmedPostalCode ?? DBNull.Value);
      fallbackCmd.Parameters.AddWithValue("handoffTarget", (object?)trimmedHandoff ?? DBNull.Value);
      updated = await fallbackCmd.ExecuteNonQueryAsync(ct) > 0;
    }
  }

  if (!updated)
    return Results.NotFound();

  if (trimmedAdminUsername is not null || trimmedAdminEmail is not null || trimmedAdminMobile is not null)
  {
    await using var adminCmd = conn.CreateCommand();
    adminCmd.Transaction = tx;
    adminCmd.CommandText = """
            UPDATE public.portal_users
            SET username = COALESCE(@username, username),
                email = COALESCE(@email, email),
                mobile_number = COALESCE(@mobile, mobile_number)
            WHERE tenant_id = @tenantId
              AND upper(role) = 'TENANT_ADMIN'
            """;
    adminCmd.Parameters.AddWithValue("tenantId", id);
    adminCmd.Parameters.AddWithValue("username", (object?)trimmedAdminUsername ?? DBNull.Value);
    adminCmd.Parameters.AddWithValue("email", (object?)trimmedAdminEmail ?? DBNull.Value);
    adminCmd.Parameters.AddWithValue("mobile", (object?)trimmedAdminMobile ?? DBNull.Value);

    try
    {
      await adminCmd.ExecuteNonQueryAsync(ct);
    }
    catch (PostgresException)
    {
      // Keep tenant update intact if optional columns aren't present yet
    }
  }

  await tx.CommitAsync(ct);

  return Results.Ok(new
  {
    id,
    name = trimmedName,
    billingName = trimmedBillingName,
    city = trimmedCity,
    postalCode = trimmedPostalCode,
    handoffTarget = trimmedHandoff,
    adminUsername = trimmedAdminUsername,
    adminEmail = trimmedAdminEmail,
    adminMobile = trimmedAdminMobile
  });
});

// ---------------------------------------------------------------------------
// Auth, Bootstrap, Password Recovery & Role-Based Staff / Counter Management
// ---------------------------------------------------------------------------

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

  var expectedBootstrapKey = config["Auth:BootstrapKey"]
      ?? Environment.GetEnvironmentVariable("TOKENFLOW_BOOTSTRAP_KEY");
  if (!string.IsNullOrWhiteSpace(expectedBootstrapKey) &&
      !string.Equals(req.BootstrapKey, expectedBootstrapKey, StringComparison.Ordinal))
    return Results.Unauthorized();

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var tx = await conn.BeginTransactionAsync(ct);

  await using (var checkCmd = conn.CreateCommand())
  {
    checkCmd.Transaction = tx;
    checkCmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM public.portal_users
                WHERE upper(role) = 'SUPER_ADMIN' AND is_active = true
            )
            """;
    if (Convert.ToBoolean(await checkCmd.ExecuteScalarAsync(ct)))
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
  var counters = Array.Empty<Guid>();
  var principal = new PortalPrincipal(userId, PortalRoles.SuperAdmin, null, displayName, true, expiresAt, counters);
  var token = auth.IssueToken(principal);

  return Results.Created("/api/auth/me", new
  {
    Token = token,
    UserId = userId,
    Role = PortalRoles.SuperAdmin,
    TenantId = (Guid?)null,
    DisplayName = displayName,
    CanExport = true,
    AssignedCounterIds = counters,
    ExpiresAt = expiresAt,
    MustChangePassword = false
  });
});

app.MapPost("/api/auth/login", async (
    LoginRequest req,
    NpgsqlDataSource? dataSource,
    PortalAuthService auth,
    CancellationToken ct) =>
{
  if (dataSource is null)
    return Results.Json(new { message = "Role login requires Postgres (Features:UsePostgres = true)." }, statusCode: 501);

  var normalizedRole = PortalRoles.Normalize(req.Role);
  if (!PortalRoles.All.Contains(normalizedRole))
    return Results.BadRequest(new { message = "Unsupported role." });

  if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
    return Results.BadRequest(new { message = "Username and password are required." });

  await using var conn = await dataSource.OpenConnectionAsync(ct);

  Guid userId;
  Guid? tenantId;
  string role;
  string displayName;
  string passwordHash;
  bool canExport;
  bool isActive;
  bool mustChangePassword = false;

  await using (var cmd = conn.CreateCommand())
  {
    cmd.CommandText = """
            SELECT id, tenant_id, role, display_name, password_hash, can_export, is_active
            FROM public.portal_users
            WHERE lower(username) = lower(@username)
            LIMIT 1
            """;
    cmd.Parameters.AddWithValue("username", req.Username.Trim());

    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return Results.Unauthorized();

    userId = reader.GetGuid(0);
    tenantId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
    role = PortalRoles.Normalize(reader.GetString(2));
    displayName = reader.GetString(3);
    passwordHash = reader.GetString(4);
    canExport = reader.GetBoolean(5);
    isActive = reader.GetBoolean(6);
  }

  if (!isActive || !PortalAuthService.VerifyPassword(req.Password, passwordHash))
    return Results.Unauthorized();

  if (!string.Equals(role, normalizedRole, StringComparison.OrdinalIgnoreCase))
    return Results.Forbid();

  if (!string.Equals(role, PortalRoles.SuperAdmin, StringComparison.OrdinalIgnoreCase))
  {
    if (tenantId is null)
      return Results.Forbid();
    if (req.TenantId.HasValue && tenantId != req.TenantId.Value)
      return Results.Forbid();
  }

  await using (var flagCmd = conn.CreateCommand())
  {
    flagCmd.CommandText = """
            SELECT COALESCE(must_change_password, false)
            FROM public.portal_users
            WHERE id = @userId
            """;
    flagCmd.Parameters.AddWithValue("userId", userId);
    try
    {
      var flagObj = await flagCmd.ExecuteScalarAsync(ct);
      if (flagObj is not null) mustChangePassword = Convert.ToBoolean(flagObj);
    }
    catch (PostgresException)
    {
      mustChangePassword = false;
    }
  }

  var assignedCounters = new List<Guid>();
  await using (var cCmd = conn.CreateCommand())
  {
    cCmd.CommandText = """
            SELECT counter_id
            FROM public.counter_assignments
            WHERE user_id = @userId
            """;
    cCmd.Parameters.AddWithValue("userId", userId);
    await using var cr = await cCmd.ExecuteReaderAsync(ct);
    while (await cr.ReadAsync(ct))
      assignedCounters.Add(cr.GetGuid(0));
  }

  var expiresAt = DateTimeOffset.UtcNow.AddHours(12);
  var principal = new PortalPrincipal(userId, role, tenantId, displayName, canExport, expiresAt, assignedCounters);
  var token = auth.IssueToken(principal);

  return Results.Ok(new
  {
    Token = token,
    UserId = userId,
    Role = role,
    TenantId = tenantId,
    DisplayName = displayName,
    CanExport = canExport,
    AssignedCounterIds = assignedCounters,
    ExpiresAt = expiresAt,
    MustChangePassword = mustChangePassword
  });
});

app.MapGet("/api/auth/me", async (
    HttpContext ctx,
    PortalAuthService auth,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out var principal))
    return Results.Unauthorized();

  var mustChangePassword = false;
  if (dataSource is not null)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COALESCE(must_change_password, false) FROM public.portal_users WHERE id = @id";
    cmd.Parameters.AddWithValue("id", principal.UserId);
    try
    {
      var val = await cmd.ExecuteScalarAsync(ct);
      if (val is not null) mustChangePassword = Convert.ToBoolean(val);
    }
    catch (PostgresException)
    {
      mustChangePassword = false;
    }
  }

  return Results.Ok(new
  {
    principal.UserId,
    principal.Role,
    principal.TenantId,
    principal.DisplayName,
    principal.CanExport,
    AssignedCounterIds = principal.EffectiveCounterIds,
    principal.ExpiresAt,
    MustChangePassword = mustChangePassword
  });
});

app.MapPost("/api/auth/request-password-reset", async (
    RequestPasswordResetRequest req,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (dataSource is null)
    return Results.Json(new { message = "Password reset requires Postgres." }, statusCode: 501);

  if (string.IsNullOrWhiteSpace(req.Username) ||
      string.IsNullOrWhiteSpace(req.Email) ||
      string.IsNullOrWhiteSpace(req.MobileNumber))
    return Results.BadRequest(new { message = "Username, email, and mobile number are required." });

  await using var conn = await dataSource.OpenConnectionAsync(ct);

  Guid? userId = null;
  await using (var findCmd = conn.CreateCommand())
  {
    findCmd.CommandText = """
            SELECT id
            FROM public.portal_users
            WHERE lower(username) = lower(@username)
              AND lower(COALESCE(email, '')) = lower(@email)
              AND regexp_replace(COALESCE(mobile_number, ''), '[^0-9]', '', 'g') =
                  regexp_replace(@mobile, '[^0-9]', '', 'g')
              AND is_active = true
            LIMIT 1
            """;
    findCmd.Parameters.AddWithValue("username", req.Username.Trim());
    findCmd.Parameters.AddWithValue("email", req.Email.Trim());
    findCmd.Parameters.AddWithValue("mobile", req.MobileNumber.Trim());

    var res = await findCmd.ExecuteScalarAsync(ct);
    if (res is Guid g) userId = g;
  }

  if (userId is null)
    return Results.Ok(new { message = "If the details match, an OTP has been dispatched." });

  var otp = Random.Shared.Next(100000, 999999).ToString();
  var otpHash = PortalAuthService.HashPassword(otp);
  var expiresAt = DateTimeOffset.UtcNow.AddMinutes(10);

  await using (var insCmd = conn.CreateCommand())
  {
    insCmd.CommandText = """
            INSERT INTO public.password_reset_otps (id, user_id, otp_hash, expires_at)
            VALUES (@id, @userId, @otpHash, @expiresAt)
            """;
    insCmd.Parameters.AddWithValue("id", Guid.NewGuid());
    insCmd.Parameters.AddWithValue("userId", userId.Value);
    insCmd.Parameters.AddWithValue("otpHash", otpHash);
    insCmd.Parameters.AddWithValue("expiresAt", expiresAt);
    await insCmd.ExecuteNonQueryAsync(ct);
  }

  return Results.Ok(new
  {
    message = "OTP generated for email and mobile verification.",
    expiresAt,
    devOtp = app.Environment.IsDevelopment() ? otp : null
  });
});

app.MapPost("/api/auth/reset-password", async (
    ResetPasswordRequest req,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (dataSource is null)
    return Results.Json(new { message = "Password reset requires Postgres." }, statusCode: 501);

  if (string.IsNullOrWhiteSpace(req.Username) ||
      string.IsNullOrWhiteSpace(req.Otp) ||
      req.NewPassword.Trim().Length < 6)
    return Results.BadRequest(new { message = "Username, OTP, and a new password (min 6 chars) are required." });

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var tx = await conn.BeginTransactionAsync(ct);

  Guid userId;
  await using (var uCmd = conn.CreateCommand())
  {
    uCmd.Transaction = tx;
    uCmd.CommandText = """
            SELECT id FROM public.portal_users
            WHERE lower(username) = lower(@username) AND is_active = true
            LIMIT 1
            """;
    uCmd.Parameters.AddWithValue("username", req.Username.Trim());
    var obj = await uCmd.ExecuteScalarAsync(ct);
    if (obj is not Guid g) return Results.BadRequest(new { message = "Invalid or expired OTP." });
    userId = g;
  }

  Guid? otpId = null;
  await using (var oCmd = conn.CreateCommand())
  {
    oCmd.Transaction = tx;
    oCmd.CommandText = """
            SELECT id, otp_hash
            FROM public.password_reset_otps
            WHERE user_id = @userId
              AND used_at IS NULL
              AND expires_at > now()
            ORDER BY created_at DESC
            LIMIT 1
            """;
    oCmd.Parameters.AddWithValue("userId", userId);
    await using var r = await oCmd.ExecuteReaderAsync(ct);
    if (await r.ReadAsync(ct))
    {
      var candidateId = r.GetGuid(0);
      var storedHash = r.GetString(1);
      if (PortalAuthService.VerifyPassword(req.Otp.Trim(), storedHash))
        otpId = candidateId;
    }
  }

  if (otpId is null)
    return Results.BadRequest(new { message = "Invalid or expired OTP." });

  var newHash = PortalAuthService.HashPassword(req.NewPassword);

  await using (var updUser = conn.CreateCommand())
  {
    updUser.Transaction = tx;
    updUser.CommandText = """
            UPDATE public.portal_users
            SET password_hash = @hash,
                must_change_password = false
            WHERE id = @userId
            """;
    updUser.Parameters.AddWithValue("hash", newHash);
    updUser.Parameters.AddWithValue("userId", userId);
    await updUser.ExecuteNonQueryAsync(ct);
  }

  await using (var markUsed = conn.CreateCommand())
  {
    markUsed.Transaction = tx;
    markUsed.CommandText = "UPDATE public.password_reset_otps SET used_at = now() WHERE id = @id";
    markUsed.Parameters.AddWithValue("id", otpId.Value);
    await markUsed.ExecuteNonQueryAsync(ct);
  }

  await tx.CommitAsync(ct);
  return Results.Ok(new { message = "Password updated. You can now sign in." });
});

app.MapPost("/api/auth/change-password", async (
    ChangePasswordRequest req,
    HttpContext ctx,
    PortalAuthService auth,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out var principal))
    return Results.Unauthorized();
  if (dataSource is null)
    return Results.Json(new { message = "Requires Postgres." }, statusCode: 501);

  if (req.NewPassword.Trim().Length < 6)
    return Results.BadRequest(new { message = "New password must be at least 6 characters." });

  await using var conn = await dataSource.OpenConnectionAsync(ct);

  string currentHash;
  await using (var getCmd = conn.CreateCommand())
  {
    getCmd.CommandText = "SELECT password_hash FROM public.portal_users WHERE id = @id";
    getCmd.Parameters.AddWithValue("id", principal.UserId);
    var val = await getCmd.ExecuteScalarAsync(ct);
    if (val is not string h) return Results.NotFound();
    currentHash = h;
  }

  if (!PortalAuthService.VerifyPassword(req.CurrentPassword, currentHash))
    return Results.BadRequest(new { message = "Current password is incorrect." });

  var nextHash = PortalAuthService.HashPassword(req.NewPassword);
  await using var updCmd = conn.CreateCommand();
  updCmd.CommandText = """
        UPDATE public.portal_users
        SET password_hash = @hash, must_change_password = false
        WHERE id = @id
        """;
  updCmd.Parameters.AddWithValue("hash", nextHash);
  updCmd.Parameters.AddWithValue("id", principal.UserId);
  await updCmd.ExecuteNonQueryAsync(ct);

  return Results.Ok(new { message = "Password changed." });
});

app.MapPost("/api/tenants/{tenantId:guid}/admin-account", async (
    Guid tenantId,
    EnrollTenantAdminRequest req,
    HttpContext ctx,
    PortalAuthService auth,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin))
    return Results.Unauthorized();
  if (dataSource is null)
    return Results.Json(new { message = "Requires Postgres." }, statusCode: 501);

  if (string.IsNullOrWhiteSpace(req.Username) || req.Password.Trim().Length < 4)
    return Results.BadRequest(new { message = "Username and password (min 4 chars) are required." });

  await UpsertTenantAdminOnEnrollmentAsync(
      dataSource,
      tenantId,
      req.Username,
      req.Password,
      req.DisplayName,
      req.Email,
      req.MobileNumber,
      req.MustChangePassword ?? true,
      ct);

  return Results.Ok(new
  {
    tenantId,
    username = req.Username.Trim(),
    email = req.Email?.Trim().ToLowerInvariant(),
    mobileNumber = req.MobileNumber?.Trim(),
    mustChangePassword = req.MustChangePassword ?? true
  });
});

app.MapGet("/api/tenants/{tenantId:guid}/counters", async (
    Guid tenantId,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (dataSource is null) return Results.Ok(Array.Empty<ServiceCounterDto>());

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var cmd = conn.CreateCommand();
  cmd.CommandText = """
        SELECT id, tenant_id, name, code, is_active, sort_order
        FROM public.service_counters
        WHERE tenant_id = @tenantId
        ORDER BY sort_order, name
        """;
  cmd.Parameters.AddWithValue("tenantId", tenantId);

  var list = new List<ServiceCounterDto>();
  await using var r = await cmd.ExecuteReaderAsync(ct);
  while (await r.ReadAsync(ct))
  {
    list.Add(new ServiceCounterDto(
        r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetInt32(5)));
  }
  return Results.Ok(list);
});

app.MapPost("/api/tenants/{tenantId:guid}/counters", async (
    Guid tenantId,
    UpsertServiceCounterRequest req,
    HttpContext ctx,
    PortalAuthService auth,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin))
    return Results.Unauthorized();
  if (dataSource is null)
    return Results.Json(new { message = "Requires Postgres." }, statusCode: 501);

  var counterId = Guid.NewGuid();
  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var cmd = conn.CreateCommand();
  cmd.CommandText = """
        INSERT INTO public.service_counters (id, tenant_id, name, code, is_active, sort_order)
        VALUES (@id, @tenantId, @name, @code, @isActive, @sortOrder)
        ON CONFLICT (tenant_id, code) DO UPDATE SET
            name = EXCLUDED.name,
            is_active = EXCLUDED.is_active,
            sort_order = EXCLUDED.sort_order
        RETURNING id, tenant_id, name, code, is_active, sort_order
        """;
  cmd.Parameters.AddWithValue("id", counterId);
  cmd.Parameters.AddWithValue("tenantId", tenantId);
  cmd.Parameters.AddWithValue("name", req.Name.Trim());
  cmd.Parameters.AddWithValue("code", req.Code.Trim().ToUpperInvariant());
  cmd.Parameters.AddWithValue("isActive", req.IsActive);
  cmd.Parameters.AddWithValue("sortOrder", req.SortOrder);

  await using var r = await cmd.ExecuteReaderAsync(ct);
  await r.ReadAsync(ct);
  return Results.Ok(new ServiceCounterDto(
      r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetBoolean(4), r.GetInt32(5)));
});

app.MapGet("/api/tenants/{tenantId:guid}/staff", async (
    Guid tenantId,
    HttpContext ctx,
    NpgsqlDataSource? dataSource,
    PortalAuthService auth,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin, PortalRoles.Receptionist))
    return Results.Unauthorized();
  if (dataSource is null)
    return Results.Ok(Array.Empty<StaffMemberDto>());

  await using var conn = await dataSource.OpenConnectionAsync(ct);

  var assignments = new Dictionary<Guid, List<Guid>>();
  await using (var aCmd = conn.CreateCommand())
  {
    aCmd.CommandText = """
            SELECT user_id, counter_id
            FROM public.counter_assignments
            WHERE tenant_id = @tenantId
            """;
    aCmd.Parameters.AddWithValue("tenantId", tenantId);
    await using var ar = await aCmd.ExecuteReaderAsync(ct);
    while (await ar.ReadAsync(ct))
    {
      var uid = ar.GetGuid(0);
      if (!assignments.TryGetValue(uid, out var list))
      {
        list = new List<Guid>();
        assignments[uid] = list;
      }
      list.Add(ar.GetGuid(1));
    }
  }

  var staff = new List<StaffMemberDto>();
  await using (var cmd = conn.CreateCommand())
  {
    cmd.CommandText = """
            SELECT id, tenant_id, display_name, username, role, can_export, is_active
            FROM public.portal_users
            WHERE tenant_id = @tenantId
              AND upper(role) IN ('FRONT_DESK', 'COUNTER_OPERATOR', 'FULFILLMENT')
            ORDER BY role, display_name
            """;
    cmd.Parameters.AddWithValue("tenantId", tenantId);

    await using var r = await cmd.ExecuteReaderAsync(ct);
    while (await r.ReadAsync(ct))
    {
      var uid = r.GetGuid(0);
      assignments.TryGetValue(uid, out var counterIds);
      staff.Add(new StaffMemberDto(
          uid,
          r.GetGuid(1),
          r.GetString(2),
          r.GetString(3),
          PortalRoles.Normalize(r.GetString(4)),
          r.GetBoolean(5),
          r.GetBoolean(6),
          counterIds ?? new List<Guid>()));
    }
  }

  return Results.Ok(staff);
});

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

  var normalizedRole = PortalRoles.Normalize(req.Role);
  if (!PortalRoles.TenantStaff.Contains(normalizedRole))
    return Results.BadRequest(new { message = "Staff role must be FRONT_DESK or COUNTER_OPERATOR." });

  if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Username) || req.Password.Length < 4)
    return Results.BadRequest(new { message = "Name, username, and password (min 4 chars) are required." });

  var passwordHash = PortalAuthService.HashPassword(req.Password);

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var tx = await conn.BeginTransactionAsync(ct);

  Guid staffId;
  await using (var cmd = conn.CreateCommand())
  {
    cmd.Transaction = tx;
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
    cmd.Parameters.AddWithValue("id", Guid.NewGuid());
    cmd.Parameters.AddWithValue("tenantId", tenantId);
    cmd.Parameters.AddWithValue("role", normalizedRole);
    cmd.Parameters.AddWithValue("username", req.Username.Trim());
    cmd.Parameters.AddWithValue("name", req.Name.Trim());
    cmd.Parameters.AddWithValue("hash", passwordHash);
    cmd.Parameters.AddWithValue("isActive", req.IsActive);

    await using var r = await cmd.ExecuteReaderAsync(ct);
    await r.ReadAsync(ct);
    staffId = r.GetGuid(0);
  }

  await using (var delCmd = conn.CreateCommand())
  {
    delCmd.Transaction = tx;
    delCmd.CommandText = "DELETE FROM public.counter_assignments WHERE user_id = @userId AND tenant_id = @tenantId";
    delCmd.Parameters.AddWithValue("userId", staffId);
    delCmd.Parameters.AddWithValue("tenantId", tenantId);
    await delCmd.ExecuteNonQueryAsync(ct);
  }

  var assigned = (req.AssignedCounterIds ?? Array.Empty<Guid>()).Distinct().ToArray();
  foreach (var counterId in assigned)
  {
    await using var insCmd = conn.CreateCommand();
    insCmd.Transaction = tx;
    insCmd.CommandText = """
            INSERT INTO public.counter_assignments (id, tenant_id, user_id, counter_id)
            VALUES (@id, @tenantId, @userId, @counterId)
            ON CONFLICT (user_id, counter_id) DO NOTHING
            """;
    insCmd.Parameters.AddWithValue("id", Guid.NewGuid());
    insCmd.Parameters.AddWithValue("tenantId", tenantId);
    insCmd.Parameters.AddWithValue("userId", staffId);
    insCmd.Parameters.AddWithValue("counterId", counterId);
    await insCmd.ExecuteNonQueryAsync(ct);
  }

  await tx.CommitAsync(ct);

  return Results.Ok(new StaffMemberDto(
      staffId, tenantId, req.Name.Trim(), req.Username.Trim(), normalizedRole, false, req.IsActive, assigned));
});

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
  cmd.CommandText = "DELETE FROM public.portal_users WHERE id = @staffId AND tenant_id = @tenantId";
  cmd.Parameters.AddWithValue("staffId", staffId);
  cmd.Parameters.AddWithValue("tenantId", tenantId);

  return await cmd.ExecuteNonQueryAsync(ct) == 0 ? Results.NotFound() : Results.NoContent();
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

app.MapGet("/api/tenants/{tenantId:guid}/tokens/scoped", async (
    Guid tenantId,
    HttpContext ctx,
    PortalAuthService auth,
    ITokenStore store,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out var principal, tenantId))
    return Results.Unauthorized();

  var allTokens = await store.GetTokensAsync(tenantId, ct);
  if (principal.Role is PortalRoles.SuperAdmin or PortalRoles.TenantAdmin)
    return Results.Ok(allTokens);

  if (dataSource is null)
    return Results.Ok(Array.Empty<object>());

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  var allowedIds = new HashSet<Guid>();

  if (principal.Role == PortalRoles.Receptionist)
  {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
            SELECT id FROM public.tokens
            WHERE tenant_id = @tenantId
              AND (created_by_user_id = @userId OR created_by_user_id IS NULL)
            """;
    cmd.Parameters.AddWithValue("tenantId", tenantId);
    cmd.Parameters.AddWithValue("userId", principal.UserId);
    await using var r = await cmd.ExecuteReaderAsync(ct);
    while (await r.ReadAsync(ct)) allowedIds.Add(r.GetGuid(0));
  }
  else if (principal.Role == PortalRoles.CounterOperator)
  {
    await using var cmd = conn.CreateCommand();
    if (principal.EffectiveCounterIds.Count == 0)
    {
      cmd.CommandText = """
              SELECT id FROM public.tokens
              WHERE tenant_id = @tenantId
                AND is_paid = true
                AND (
                  assigned_user_id = @userId
                  OR (assigned_user_id IS NULL AND counter_id IS NULL)
                )
              """;
    }
    else
    {
      cmd.CommandText = """
              SELECT id FROM public.tokens
              WHERE tenant_id = @tenantId
                AND is_paid = true
                AND (
                  assigned_user_id = @userId
                  OR (assigned_user_id IS NULL AND (counter_id = ANY(@counterIds) OR counter_id IS NULL))
                )
              """;
      cmd.Parameters.AddWithValue("counterIds", principal.EffectiveCounterIds.ToArray());
    }
    cmd.Parameters.AddWithValue("tenantId", tenantId);
    cmd.Parameters.AddWithValue("userId", principal.UserId);
    await using var r = await cmd.ExecuteReaderAsync(ct);
    while (await r.ReadAsync(ct)) allowedIds.Add(r.GetGuid(0));
  }
  else
  {
    return Results.Forbid();
  }

  return Results.Ok(allTokens.Where(t => allowedIds.Contains(t.Id)));
});

app.MapPost("/api/queues/{queueId:guid}/tokens", async (
    Guid queueId,
    CreateTokenRequest req,
    HttpContext ctx,
    PortalAuthService auth,
    ITokenStore store,
    NpgsqlDataSource? dataSource,
    IHubContext<TokenHub> hub,
    CancellationToken ct) =>
{
  var queue = await store.GetQueueAsync(req.TenantId, queueId, ct);
  if (queue is null) return Results.NotFound("Queue not found.");

  var token = await store.CreateTokenAsync(queue, req, ct);

  if (dataSource is not null &&
      auth.TryParseToken(ctx.Request.Headers.Authorization.FirstOrDefault(), out var principal) &&
      principal is not null)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
            UPDATE public.tokens
            SET created_by_user_id = @userId
            WHERE id = @tokenId AND tenant_id = @tenantId
            """;
    cmd.Parameters.AddWithValue("userId", principal.UserId);
    cmd.Parameters.AddWithValue("tokenId", token.Id);
    cmd.Parameters.AddWithValue("tenantId", req.TenantId);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  await hub.Clients.Group($"tenant:{req.TenantId}").SendAsync("TokenCreated", token, ct);
  return Results.Created($"/api/tokens/{token.Id}", token);
});

app.MapPatch("/api/tenants/{tenantId:guid}/tokens/{tokenId:guid}/status", async (
    Guid tenantId,
    Guid tokenId,
    UpdateTokenStatusRequest req,
    HttpContext ctx,
    PortalAuthService auth,
    ITokenStore store,
    IHubContext<TokenHub> hub,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  var normalizedStatus = (req.Status ?? string.Empty).Trim().ToUpperInvariant();
  if (ctx.Request.Headers.Authorization.Count > 0)
  {
    if (!TryAuthorize(ctx, auth, out var principal, tenantId,
        PortalRoles.SuperAdmin, PortalRoles.TenantAdmin, PortalRoles.Receptionist, PortalRoles.CounterOperator))
      return Results.Unauthorized();

    if (principal.Role == PortalRoles.CounterOperator &&
        normalizedStatus is "CALLED" or "SERVING" or "DONE")
    {
      var currentTokens = await store.GetTokensAsync(tenantId, ct);
      var existing = currentTokens.FirstOrDefault(t => t.Id == tokenId);
      if (existing is null) return Results.NotFound();
      if (!existing.IsPaid)
        return Results.Conflict(new { message = "Payment must be marked PAID by Reception before counter processing." });
    }
  }

  var updated = await store.UpdateStatusAsync(tenantId, tokenId, req, ct);
  if (updated is null) return Results.NotFound();

  await BroadcastTokenUpdatedAsync(hub, tenantId, dataSource, updated, ct);
  return Results.Ok(updated);
});

app.MapPost("/api/tenants/{tenantId:guid}/tokens/{tokenId:guid}/validate", async (
    Guid tenantId,
    Guid tokenId,
    ValidateTokenRequestEx req,
    HttpContext ctx,
    NpgsqlDataSource? dataSource,
    PortalAuthService auth,
    IHubContext<TokenHub> hubContext,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out var principal, tenantId,
      PortalRoles.SuperAdmin, PortalRoles.TenantAdmin, PortalRoles.Receptionist))
    return Results.Unauthorized();
  if (dataSource is null)
    return Results.Json(new { message = "Token validation requires Postgres." }, statusCode: 501);

  var shouldMarkPaid = req.MarkPaid == true;
  var normalizedPaymentMethod = shouldMarkPaid && !string.IsNullOrWhiteSpace(req.PaymentMethod)
      ? req.PaymentMethod.Trim().ToUpperInvariant()
      : null;

  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var cmd = conn.CreateCommand();
  cmd.CommandText = """
        UPDATE public.tokens
        SET is_validated = @isValidated,
            validated_at = CASE WHEN @isValidated THEN now() ELSE NULL END,
            is_paid = CASE WHEN @markPaid = true THEN true ELSE is_paid END,
            payment_method = CASE WHEN @markPaid = true THEN COALESCE(@paymentMethod, payment_method) ELSE payment_method END,
            counter_id = COALESCE(@counterId, counter_id),
            assigned_user_id = CASE
                WHEN @isValidated THEN COALESCE(@assignedUserId, assigned_user_id)
                ELSE assigned_user_id
            END,
            assigned_by_user_id = CASE
                WHEN @isValidated AND @assignedUserId IS NOT NULL THEN @assignedByUserId
                ELSE assigned_by_user_id
            END,
            assigned_by_name = CASE
                WHEN @isValidated AND @assignedUserId IS NOT NULL THEN @assignedByName
                ELSE assigned_by_name
            END,
            assigned_at = CASE
                WHEN @isValidated AND @assignedUserId IS NOT NULL THEN now()
                ELSE assigned_at
            END
        WHERE id = @tokenId AND tenant_id = @tenantId
        RETURNING id, tenant_id, token_code, status, is_paid, is_validated, validated_at,
                  payment_method, total_minor, service_date, counter_id,
                  assigned_user_id, assigned_by_user_id, assigned_by_name, assigned_at
        """;
  cmd.Parameters.AddWithValue("isValidated", req.IsValidated);
  cmd.Parameters.AddWithValue("markPaid", shouldMarkPaid);
  cmd.Parameters.AddWithValue("paymentMethod", (object?)normalizedPaymentMethod ?? DBNull.Value);
  cmd.Parameters.AddWithValue("counterId", (object?)req.CounterId ?? DBNull.Value);
  cmd.Parameters.AddWithValue("assignedUserId", (object?)req.AssignedUserId ?? DBNull.Value);
  cmd.Parameters.AddWithValue("assignedByUserId", principal.UserId);
  cmd.Parameters.AddWithValue("assignedByName", (object?)principal.DisplayName ?? DBNull.Value);
  cmd.Parameters.AddWithValue("tokenId", tokenId);
  cmd.Parameters.AddWithValue("tenantId", tenantId);

  await using var r = await cmd.ExecuteReaderAsync(ct);
  if (!await r.ReadAsync(ct)) return Results.NotFound();

  var serviceDateValue = r.IsDBNull(9)
      ? DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd")
      : r.GetValue(9) switch
      {
        DateOnly d => d.ToString("yyyy-MM-dd"),
        DateTime dt => DateOnly.FromDateTime(dt).ToString("yyyy-MM-dd"),
        _ => Convert.ToString(r.GetValue(9)) ?? string.Empty
      };

  var paymentMethodValue = r.IsDBNull(7) ? null : Convert.ToString(r.GetValue(7));
  var totalMinorValue = r.IsDBNull(8) ? 0L : Convert.ToInt64(r.GetValue(8));
  var isPaidValue = r.GetBoolean(4);
  var isValidatedValue = r.GetBoolean(5);

  var payload = new
  {
    Id = r.GetGuid(0),
    TenantId = r.GetGuid(1),
    TokenCode = r.GetString(2),
    Status = Convert.ToString(r.GetValue(3)) ?? string.Empty,
    IsPaid = isPaidValue,
    PaymentStatus = isPaidValue ? "PAID" : "PENDING",
    IsValidated = isValidatedValue,
    VerificationStatus = isValidatedValue ? "VERIFIED" : "PENDING",
    ValidatedAt = r.IsDBNull(6) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(6),
    PaymentMethod = paymentMethodValue,
    TotalMinor = totalMinorValue,
    ServiceDate = serviceDateValue,
    CounterId = r.IsDBNull(10) ? (Guid?)null : r.GetGuid(10),
    AssignedUserId = r.IsDBNull(11) ? (Guid?)null : r.GetGuid(11),
    AssignedByUserId = r.IsDBNull(12) ? (Guid?)null : r.GetGuid(12),
    AssignedByName = r.IsDBNull(13) ? null : r.GetString(13),
    AssignedAt = r.IsDBNull(14) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(14)
  };

  await BroadcastTokenUpdatedAsync(hubContext, tenantId, dataSource, payload, ct);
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
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, tenantId,
      PortalRoles.SuperAdmin, PortalRoles.TenantAdmin, PortalRoles.Receptionist))
    return Results.Unauthorized();

  var updated = await store.SetTokenPaymentAsync(tenantId, tokenId, request.IsPaid, ct);
  if (updated is null) return Results.NotFound();

  await BroadcastTokenUpdatedAsync(hubContext, tenantId, dataSource, updated, ct);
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

app.MapPut("/api/tenants/{tenantId:guid}/catalog/{itemId:guid}", async (
    Guid tenantId,
    Guid itemId,
    UpdateCatalogItemRequest req,
    HttpContext ctx,
    PortalAuthService auth,
    NpgsqlDataSource? dataSource,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin))
    return Results.Unauthorized();
  if (dataSource is null)
    return Results.Json(new { message = "Catalog update requires Postgres." }, statusCode: 501);

  if (string.IsNullOrWhiteSpace(req.Name))
    return Results.BadRequest(new { message = "Name is required." });

  var trimmedName = req.Name.Trim();
  var trimmedCategory = string.IsNullOrWhiteSpace(req.Category) ? null : req.Category.Trim();
  var priceMinor = Math.Max(0L, req.UnitPriceMinor);

  await using var conn = await dataSource.OpenConnectionAsync(ct);

  try
  {
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = """
            UPDATE public.tenant_catalog_items
            SET name = @name,
                category = @category,
                unit_price_minor = @priceMinor,
                is_active = COALESCE(@isActive, is_active)
            WHERE id = @itemId AND tenant_id = @tenantId
            RETURNING id, tenant_id, name, category, unit_price_minor, is_active
            """;
    cmd.Parameters.AddWithValue("itemId", itemId);
    cmd.Parameters.AddWithValue("tenantId", tenantId);
    cmd.Parameters.AddWithValue("name", trimmedName);
    cmd.Parameters.AddWithValue("category", (object?)trimmedCategory ?? DBNull.Value);
    cmd.Parameters.AddWithValue("priceMinor", priceMinor);
    cmd.Parameters.AddWithValue("isActive", (object?)req.IsActive ?? DBNull.Value);

    await using var r = await cmd.ExecuteReaderAsync(ct);
    if (!await r.ReadAsync(ct)) return Results.NotFound();

    return Results.Ok(new
    {
      id = r.GetGuid(0),
      tenantId = r.GetGuid(1),
      name = r.GetString(2),
      category = r.IsDBNull(3) ? null : r.GetString(3),
      unitPriceMinor = Convert.ToInt64(r.GetValue(4)),
      isActive = r.GetBoolean(5)
    });
  }
  catch (PostgresException)
  {
    await using var fallbackCmd = conn.CreateCommand();
    fallbackCmd.CommandText = """
            UPDATE public.catalog_items
            SET name = @name,
                category = @category,
                price_minor = @priceMinor,
                is_active = COALESCE(@isActive, is_active)
            WHERE id = @itemId AND tenant_id = @tenantId
            RETURNING id, tenant_id, name, category, price_minor, is_active
            """;
    fallbackCmd.Parameters.AddWithValue("itemId", itemId);
    fallbackCmd.Parameters.AddWithValue("tenantId", tenantId);
    fallbackCmd.Parameters.AddWithValue("name", trimmedName);
    fallbackCmd.Parameters.AddWithValue("category", (object?)trimmedCategory ?? DBNull.Value);
    fallbackCmd.Parameters.AddWithValue("priceMinor", priceMinor);
    fallbackCmd.Parameters.AddWithValue("isActive", (object?)req.IsActive ?? DBNull.Value);

    await using var r = await fallbackCmd.ExecuteReaderAsync(ct);
    if (!await r.ReadAsync(ct)) return Results.NotFound();

    return Results.Ok(new
    {
      id = r.GetGuid(0),
      tenantId = r.GetGuid(1),
      name = r.GetString(2),
      category = r.IsDBNull(3) ? null : r.GetString(3),
      unitPriceMinor = Convert.ToInt64(r.GetValue(4)),
      isActive = r.GetBoolean(5)
    });
  }
});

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
  var wrapup = await store.UpsertWrapUpAsync(tenantId, date, canArchive, ct);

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
    ArchivedForTenant = canArchive,
    CanExport = canExport,
    PurgedCustomerData = purged,
    UpgradePrompt = canArchive ? null : "Free plan shows today's summary only. Upgrade to Basic/Pro to archive & export history."
  });
});

app.MapPatch("/api/tenants/{tenantId:guid}/open", async (
    Guid tenantId,
    SetTenantOpenRequest req,
    NpgsqlDataSource dataSource,
    HttpContext ctx,
    PortalAuthService auth,
    CancellationToken ct) =>
{
  if (!TryAuthorize(ctx, auth, out _, tenantId, PortalRoles.SuperAdmin, PortalRoles.TenantAdmin))
    return Results.Unauthorized();

  await using var cmd = dataSource.CreateCommand("""
        UPDATE public.tenants
        SET is_open = @isOpen
        WHERE id = @tenantId
        RETURNING id, is_active, is_open;
    """);
  cmd.Parameters.AddWithValue("tenantId", tenantId);
  cmd.Parameters.AddWithValue("isOpen", req.IsOpen);

  await using var reader = await cmd.ExecuteReaderAsync(ct);
  if (!await reader.ReadAsync(ct))
    return Results.NotFound();

  return Results.Ok(new
  {
    id = reader.GetGuid(0),
    isActive = reader.GetBoolean(1),
    isOpen = reader.GetBoolean(2)
  });
});

app.Run();

static async Task UpsertTenantAdminOnEnrollmentAsync(
    NpgsqlDataSource dataSource,
    Guid tenantId,
    string username,
    string password,
    string? displayName,
    string? email,
    string? mobileNumber,
    bool mustChangePassword,
    CancellationToken ct)
{
  await using var conn = await dataSource.OpenConnectionAsync(ct);
  await using var tx = await conn.BeginTransactionAsync(ct);

  await using (var tCmd = conn.CreateCommand())
  {
    tCmd.Transaction = tx;
    tCmd.CommandText = """
            UPDATE public.tenants
            SET admin_email = COALESCE(@email, admin_email),
                admin_mobile = COALESCE(@mobile, admin_mobile)
            WHERE id = @tenantId
            """;
    tCmd.Parameters.AddWithValue("tenantId", tenantId);
    tCmd.Parameters.AddWithValue("email", (object?)email?.Trim().ToLowerInvariant() ?? DBNull.Value);
    tCmd.Parameters.AddWithValue("mobile", (object?)mobileNumber?.Trim() ?? DBNull.Value);
    try
    {
      await tCmd.ExecuteNonQueryAsync(ct);
    }
    catch (PostgresException)
    {
      // Safe fallback before migration adds admin_email/admin_mobile to tenants
    }
  }

  var hash = PortalAuthService.HashPassword(password);
  var resolvedName = string.IsNullOrWhiteSpace(displayName) ? username.Trim() : displayName.Trim();

  await using (var uCmd = conn.CreateCommand())
  {
    uCmd.Transaction = tx;
    uCmd.CommandText = """
            INSERT INTO public.portal_users
                (id, tenant_id, role, username, display_name, password_hash, email, mobile_number, must_change_password, can_export, is_active)
            VALUES
                (@id, @tenantId, 'TENANT_ADMIN', @username, @displayName, @hash, @email, @mobile, @mustChange, true, true)
            ON CONFLICT (username) DO UPDATE SET
                tenant_id = EXCLUDED.tenant_id,
                role = 'TENANT_ADMIN',
                display_name = EXCLUDED.display_name,
                password_hash = EXCLUDED.password_hash,
                email = COALESCE(EXCLUDED.email, public.portal_users.email),
                mobile_number = COALESCE(EXCLUDED.mobile_number, public.portal_users.mobile_number),
                must_change_password = EXCLUDED.must_change_password,
                is_active = true
            """;
    uCmd.Parameters.AddWithValue("id", Guid.NewGuid());
    uCmd.Parameters.AddWithValue("tenantId", tenantId);
    uCmd.Parameters.AddWithValue("username", username.Trim());
    uCmd.Parameters.AddWithValue("displayName", resolvedName);
    uCmd.Parameters.AddWithValue("hash", hash);
    uCmd.Parameters.AddWithValue("email", (object?)email?.Trim().ToLowerInvariant() ?? DBNull.Value);
    uCmd.Parameters.AddWithValue("mobile", (object?)mobileNumber?.Trim() ?? DBNull.Value);
    uCmd.Parameters.AddWithValue("mustChange", mustChangePassword);
    await uCmd.ExecuteNonQueryAsync(ct);
  }

  await tx.CommitAsync(ct);
}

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

  var normalizedRole = PortalRoles.Normalize(parsed.Role);
  if (allowedRoles.Length > 0 &&
      !allowedRoles.Any(r => string.Equals(PortalRoles.Normalize(r), normalizedRole, StringComparison.OrdinalIgnoreCase)))
    return false;

  if (requiredTenantId.HasValue &&
      !string.Equals(normalizedRole, PortalRoles.SuperAdmin, StringComparison.OrdinalIgnoreCase) &&
      parsed.TenantId != requiredTenantId.Value)
    return false;

  principal = parsed with { Role = normalizedRole };
  return true;
}

static async Task BroadcastTokenUpdatedAsync(
    IHubContext<TokenHub> hub,
    Guid tenantId,
    NpgsqlDataSource? dataSource,
    object fallback,
    CancellationToken ct)
{
  if (dataSource is null)
  {
    await hub.Clients.Group($"tenant:{tenantId}").SendAsync("TokenUpdated", fallback, ct);
    return;
  }

  await hub.Clients.Group($"tenant:{tenantId}").SendAsync("TokenUpdated", fallback, ct);
}

record RequestPasswordResetRequest(string Username, string Email, string MobileNumber);
record ResetPasswordRequest(string Username, string Otp, string NewPassword);
record ChangePasswordRequest(string CurrentPassword, string NewPassword);
record EnrollTenantAdminRequest(
    string Username,
    string Password,
    string? DisplayName,
    string? Email,
    string? MobileNumber,
    bool? MustChangePassword);
record SetTenantOpenRequest(bool IsOpen);
record ValidateTokenRequestEx(
    bool IsValidated,
    bool? MarkPaid = null,
    string? PaymentMethod = null,
    Guid? CounterId = null,
    Guid? AssignedUserId = null);
