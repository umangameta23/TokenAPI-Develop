using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace TokenFlow.Api.Data;

[Table("tenants")]
public sealed class TenantEntity
{
  [Key, Column("id")] public Guid Id { get; set; }
  [Column("name")] public string Name { get; set; } = string.Empty;
  [Column("business_mode")] public string BusinessMode { get; set; } = "queue_only";
  [Column("currency_code")] public string CurrencyCode { get; set; } = "INR";
  [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
  [Column("postal_code")] public string? PostalCode { get; set; }
  [Column("slug")] public string Slug { get; set; } = string.Empty;
  [Column("handoff_target")] public string? HandoffTarget { get; set; }
  [Column("locality")] public string? Locality { get; set; }
  [Column("city")] public string? City { get; set; }
  [Column("latitude")] public double? Latitude { get; set; }
  [Column("longitude")] public double? Longitude { get; set; }
  [Column("mode")] public string Mode { get; set; } = "queue_only";
  [Column("plan")] public string Plan { get; set; } = "FREE";
  [Column("is_active")] public bool IsActive { get; set; } = true;
  [Column("can_export")] public bool CanExport { get; set; } = true;
  [Column("admin_email")] public string? AdminEmail { get; set; }
  [Column("admin_mobile")] public string? AdminMobile { get; set; }
}

[Table("queues")]
public sealed class QueueEntity
{
  [Key, Column("id")] public Guid Id { get; set; }
  [Column("tenant_id")] public Guid TenantId { get; set; }
  [Column("name")] public string Name { get; set; } = string.Empty;
  [Column("prefix")] public string Prefix { get; set; } = "Q";
  [Column("form_schema_json", TypeName = "jsonb")] public string FormSchemaJson { get; set; } = "[]";
  [Column("catalog_enabled")] public bool CatalogEnabled { get; set; }
}

[Table("tokens")]
public sealed class TokenEntity
{
  [Key, Column("id")] public Guid Id { get; set; }
  [Column("tenant_id")] public Guid TenantId { get; set; }
  [Column("queue_id")] public Guid QueueId { get; set; }
  [Column("token_code")] public string TokenCode { get; set; } = string.Empty;
  [Column("status")] public string Status { get; set; } = "WAITING";
  [Column("is_paid")] public bool IsPaid { get; set; }
  [Column("customer_name")] public string? CustomerName { get; set; }
  [Column("customer_phone_e164")] public string? CustomerPhoneE164 { get; set; }
  [Column("metadata_json", TypeName = "jsonb")] public string MetadataJson { get; set; } = "{}";
  [Column("total_minor")] public long TotalMinor { get; set; }
  [Column("service_date")] public DateOnly ServiceDate { get; set; }
  [Column("created_at")] public DateTimeOffset CreatedAt { get; set; }
  public List<TokenItemEntity> Items { get; set; } = [];
  [Column("is_validated")]
  public bool IsValidated { get; set; }

  [Column("validated_at")]
  public DateTimeOffset? ValidatedAt { get; set; }

  [Column("payment_method")]
  public string? PaymentMethod { get; set; }

  [Column("counter_id")]
  public Guid? CounterId { get; set; }

  [Column("created_by_user_id")]
  public Guid? CreatedByUserId { get; set; }

  [Column("assigned_user_id")]
  public Guid? AssignedUserId { get; set; }

  [Column("assigned_by_user_id")]
  public Guid? AssignedByUserId { get; set; }

  [Column("assigned_by_name")]
  public string? AssignedByName { get; set; }

  [Column("assigned_at")]
  public DateTimeOffset? AssignedAt { get; set; }

}

[Table("token_items")]
public sealed class TokenItemEntity
{
  [Key, Column("id")] public Guid Id { get; set; }
  [Column("token_id")] public Guid TokenId { get; set; }
  [Column("tenant_id")] public Guid TenantId { get; set; }
  [Column("item_name")] public string ItemName { get; set; } = string.Empty;
  [Column("quantity")] public int Quantity { get; set; }
  [Column("unit_price_minor")] public long UnitPriceMinor { get; set; }
  [Column("notes")] public string? Notes { get; set; }
}

[Table("tenant_subscriptions")]
public sealed class TenantSubscriptionEntity
{
  [Key, Column("tenant_id")] public Guid TenantId { get; set; }
  [Column("plan_code")] public string PlanCode { get; set; } = "FREE";
  [Column("status")] public string Status { get; set; } = "ACTIVE";
  [Column("max_history_days")] public int MaxHistoryDays { get; set; } = 1;
  [Column("can_export_reports")] public bool CanExportReports { get; set; }
  [Column("whatsapp_enabled")] public bool WhatsAppEnabled { get; set; }
  [Column("whatsapp_quota_total")] public int WhatsAppQuotaTotal { get; set; } = 100;
  [Column("whatsapp_quota_used")] public int WhatsAppQuotaUsed { get; set; }
}

[Table("daily_wrapups")]
public sealed class DailyWrapUpEntity
{
  [Key, Column("id")] public Guid Id { get; set; }
  [Column("tenant_id")] public Guid TenantId { get; set; }
  [Column("service_date")] public DateOnly ServiceDate { get; set; }
  [Column("total_tokens")] public int TotalTokens { get; set; }
  [Column("completed_tokens")] public int CompletedTokens { get; set; }
  [Column("cancelled_tokens")] public int CancelledTokens { get; set; }
  [Column("total_amount_minor")] public long TotalAmountMinor { get; set; }
  [Column("is_archived_for_tenant")] public bool IsArchivedForTenant { get; set; }
  [Column("wrapped_at")] public DateTimeOffset WrappedAt { get; set; }
}

[Table("tenant_catalog_items")]
public sealed class TenantCatalogItemEntity
{
  [Key, Column("id")] public Guid Id { get; set; }
  [Column("tenant_id")] public Guid TenantId { get; set; }
  [Column("sku_code")] public string? SkuCode { get; set; }
  [Column("name")] public string Name { get; set; } = string.Empty;
  [Column("category")] public string? Category { get; set; }
  [Column("unit_price_minor")] public long UnitPriceMinor { get; set; }
  [Column("is_active")] public bool IsActive { get; set; } = true;
  [Column("sort_order")] public int SortOrder { get; set; }
}

[Table("tenant_token_sequences")]
public sealed class TenantTokenSequenceEntity
{
  [Column("tenant_id")] public Guid TenantId { get; set; }
  [Column("service_date")] public DateOnly ServiceDate { get; set; }
  [Column("last_sequence")] public int LastSequence { get; set; }
  [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; }
}