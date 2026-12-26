namespace TokenFlow.Api.Contracts;

public enum BusinessMode { QueueOnly, OrderQueue }
public enum PlanCode { Free, Basic, Pro }
public enum SubscriptionStatus { Active, PastDue, Suspended }

public sealed record FormFieldSchema(
    string Key,
    string Label,
    string Type, // "text" | "textarea" | "select" | "number"
    bool Required = false,
    string[]? Options = null
);

public sealed record TokenItemInput(
    string? SkuCode,
    string ItemName,
    int Quantity,
    long UnitPriceMinor,
    string? Notes = null
);

public sealed record CreateTokenRequest(
    Guid TenantId,
    Guid? StationId,
    string CustomerName,
    string? CustomerPhoneE164,
    Dictionary<string, object?>? Metadata,
    IReadOnlyList<TokenItemInput>? Items
);

public sealed record UpdateTokenStatusRequest(
    string Status,
    Guid? StationId = null,
    Guid? CounterId = null);

public sealed record TokenDto(
    Guid Id,
    Guid TenantId,
    Guid QueueId,
    Guid? StationId,
    string TokenCode,
    string Status,
    string? CustomerName,
    string? CustomerPhoneE164,
    Dictionary<string, object?> Metadata,
    IReadOnlyList<TokenItemInput> Items,
    long SubtotalMinor,
    long TotalMinor,
    DateOnly ServiceDate,
    DateTimeOffset CreatedAt,
    bool IsPaid = false,
    Guid? CounterId = null,
    Guid? CreatedByUserId = null,
    Guid? AssignedUserId = null,
    Guid? AssignedByUserId = null,
    string? AssignedByName = null,
    DateTimeOffset? AssignedAt = null,
    bool IsValidated = false,
    DateTimeOffset? ValidatedAt = null,
    string? PaymentMethod = null
);

public sealed record SubscriptionDto(
    Guid TenantId,
    PlanCode Plan,
    SubscriptionStatus Status,
    int MaxHistoryDays,
    bool CanExportReports,
    bool WhatsAppEnabled,
    DateTimeOffset? ExpiresAt
);

public sealed record EnrollTenantRequest(
    string Name,
    BusinessMode Mode = BusinessMode.OrderQueue,
    string? DefaultQueueName = null,
    string? Prefix = null,
    PlanCode Plan = PlanCode.Free,
    bool WhatsAppAddon = false,
    string? Slug = null,
    string? HandoffTarget = null,
    string? Locality = null,
    string? City = null,
    string? PostalCode = null,
    double? Latitude = null,
    double? Longitude = null,
    bool CanExport = true,
    string? AdminEmail = null,
    string? AdminMobile = null
);

public sealed record EnrollTenantResponse(
    Guid TenantId,
    Guid DefaultQueueId,
    string Name,
    BusinessMode Mode,
    SubscriptionDto Subscription
);

public sealed record SetTenantStatusRequest(bool IsActive);

public sealed record UpdateTenantPlanRequest(string Plan);

public sealed record DailyWrapUpDto(
    Guid TenantId,
    DateOnly ServiceDate,
    int TotalTokens,
    int CompletedTokens,
    int CancelledTokens,
    long TotalAmountMinor,
    bool IsArchivedForTenant,
    DateTimeOffset WrappedAt
);

public sealed record WrapUpResponse(
    DailyWrapUpDto WrapUp,
    bool ArchivedForTenant,
    string? UpgradePrompt
);

public static class PlanCatalog
{
    public static (int MaxHistoryDays, bool CanExport, bool WhatsApp) For(PlanCode plan) => plan switch
    {
        PlanCode.Pro => (365, true, true),
        PlanCode.Basic => (30, true, false),
        _ => (1, false, false)
    };
}

public record UpdateTenantRequest(
    string Name,
    string? BillingName = null,
    string? City = null,
    string? PostalCode = null,
    string? HandoffTarget = null,
    string? AdminUsername = null,
    string? AdminEmail = null,
    string? AdminMobile = null);

public record UpdateCatalogItemRequest(
    string Name,
    string? Category = null,
    long UnitPriceMinor = 0,
    bool? IsActive = null);

public sealed record SetTokenPaymentRequest(bool IsPaid);
public sealed record ResetTokenSequenceRequest(string? ServiceDate);