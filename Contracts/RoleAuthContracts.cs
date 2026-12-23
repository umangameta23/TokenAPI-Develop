using System.Text.Json;
using System.Text.Json.Serialization;

namespace TokenFlow.Api.Contracts;

public static class PortalRoles
{
  public const string SuperAdmin = "SUPER_ADMIN";
  public const string TenantAdmin = "TENANT_ADMIN";
  public const string Receptionist = "FRONT_DESK";
  public const string CounterOperator = "COUNTER_OPERATOR";
  public const string LegacyFulfillment = "FULFILLMENT";

  public static readonly HashSet<string> All = new(StringComparer.OrdinalIgnoreCase)
    {
        SuperAdmin,
        TenantAdmin,
        Receptionist,
        CounterOperator,
        LegacyFulfillment
    };

  public static readonly HashSet<string> TenantStaff = new(StringComparer.OrdinalIgnoreCase)
    {
        Receptionist,
        CounterOperator,
        LegacyFulfillment
    };

  public static string Normalize(string? role)
  {
    var r = role?.Trim().ToUpperInvariant() ?? "";
    return r == LegacyFulfillment ? CounterOperator : r;
  }
}

public sealed class NullableGuidEmptyStringConverter : JsonConverter<Guid?>
{
  public override Guid? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
  {
    if (reader.TokenType == JsonTokenType.Null) return null;

    if (reader.TokenType == JsonTokenType.String)
    {
      var raw = reader.GetString();
      if (string.IsNullOrWhiteSpace(raw)) return null;
      if (Guid.TryParse(raw.Trim(), out var parsed)) return parsed;
      throw new JsonException($"Invalid Guid value: '{raw}'.");
    }

    if (reader.TryGetGuid(out var guid)) return guid;
    throw new JsonException("Expected a Guid or null.");
  }

  public override void Write(Utf8JsonWriter writer, Guid? value, JsonSerializerOptions options)
  {
    if (value.HasValue) writer.WriteStringValue(value.Value);
    else writer.WriteNullValue();
  }
}

public sealed record RegisterSuperAdminRequest(
    string Username,
    string DisplayName,
    string Password,
    string? BootstrapKey = null);

public sealed record LoginRequest(
    string Role,
    [property: JsonConverter(typeof(NullableGuidEmptyStringConverter))] Guid? TenantId,
    string Username,
    string Password);

public sealed record AuthSessionResponse(
    string Token,
    string Role,
    Guid? TenantId,
    string DisplayName,
    bool CanExport,
    IReadOnlyList<Guid> AssignedCounterIds,
    DateTimeOffset ExpiresAt);

public sealed record UpsertStaffRequest(
    string Name,
    string Username,
    string Password,
    string Role, // FRONT_DESK | COUNTER_OPERATOR
    IReadOnlyList<Guid>? AssignedCounterIds = null,
    bool IsActive = true);

public sealed record StaffMemberDto(
    Guid Id,
    Guid TenantId,
    string Name,
    string Username,
    string Role,
    bool CanExport,
    bool IsActive,
    IReadOnlyList<Guid> AssignedCounterIds);

public sealed record ServiceCounterDto(
    Guid Id,
    Guid TenantId,
    string Name,
    string Code,
    bool IsActive,
    int SortOrder);

public sealed record UpsertServiceCounterRequest(
    string Name,
    string Code,
    bool IsActive = true,
    int SortOrder = 1);

public sealed record ValidateTokenRequest(
    bool IsValidated,
    bool? MarkPaid = null,
    string? PaymentMethod = null,
    Guid? CounterId = null);

public sealed record WrapUpExportRow(
    string TokenCode,
    string Status,
    bool IsPaid,
    string TotalRupees,
    string ServiceDate);

public sealed record WrapUpRequest(
    string ServiceDate,
    bool PurgeCustomerData = false,
    IReadOnlyList<WrapUpExportRow>? ExportRows = null);