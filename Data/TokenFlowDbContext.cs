using Microsoft.EntityFrameworkCore;

namespace TokenFlow.Api.Data;

public sealed class TokenFlowDbContext(DbContextOptions<TokenFlowDbContext> options) : DbContext(options)
{
  public DbSet<TenantEntity> Tenants => Set<TenantEntity>();
  public DbSet<QueueEntity> Queues => Set<QueueEntity>();
  public DbSet<TokenEntity> Tokens => Set<TokenEntity>();
  public DbSet<TokenItemEntity> TokenItems => Set<TokenItemEntity>();
  public DbSet<TenantSubscriptionEntity> TenantSubscriptions => Set<TenantSubscriptionEntity>();
  public DbSet<DailyWrapUpEntity> DailyWrapUps => Set<DailyWrapUpEntity>();
  public DbSet<TenantCatalogItemEntity> TenantCatalogItems => Set<TenantCatalogItemEntity>();
  public DbSet<TenantTokenSequenceEntity> TenantTokenSequences => Set<TenantTokenSequenceEntity>();

  protected override void OnModelCreating(ModelBuilder modelBuilder)
  {
    modelBuilder.Entity<TokenEntity>()
        .HasMany(t => t.Items)
        .WithOne()
        .HasForeignKey(i => i.TokenId)
        .OnDelete(DeleteBehavior.Cascade);

    modelBuilder.Entity<DailyWrapUpEntity>()
        .HasIndex(w => new { w.TenantId, w.ServiceDate })
        .IsUnique();

    modelBuilder.Entity<TenantTokenSequenceEntity>()
        .HasKey(s => new { s.TenantId, s.ServiceDate });

    modelBuilder.Entity<TenantCatalogItemEntity>()
        .HasIndex(c => new { c.TenantId, c.SortOrder });
  }
}