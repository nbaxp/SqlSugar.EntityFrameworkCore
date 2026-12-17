using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>
/// 示例 DbContext：按宿主写法不声明 DbSet 属性，实体在 OnModelCreating 中注册，访问统一走 <c>context.Set&lt;T&gt;()</c>。
/// 全局约定对齐宿主 <c>BaseDbContext</c> / <c>ModelBuilderEntityConfigurationExtensions</c>：
/// Guid 主键（ValueGeneratedNever）、枚举存字符串、DateTime 双向转 UTC、
/// 具名全局过滤器（软删 + 租户）、<c>Version</c> 乐观锁、自引用树（ClientSetNull）、唯一索引。
/// </summary>
public class SampleDbContext(DbContextOptions<SampleDbContext> options) : DbContext(options)
{
    /// <summary>示例租户（宿主从登录上下文取）。</summary>
    public static readonly Guid SampleTenant = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static readonly ValueConverter<DateTime, DateTime> UtcConverter = new(
        value => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime(),
        value => DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static readonly ValueConverter<DateTime?, DateTime?> NullableUtcConverter = new(
        value => value.HasValue ? (value.Value.Kind == DateTimeKind.Utc ? value : value.Value.ToUniversalTime()) : value,
        value => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : value);

    /// <summary>当前租户：租户过滤器的比较值（不设则用示例租户）。</summary>
    public Guid TenantId { get; set; } = SampleTenant;

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Customer>(entity =>
        {
            ConfigureEntity(entity, "customers");
            entity.Property(customer => customer.Name).HasMaxLength(64).IsRequired();
            entity.HasIndex(customer => new { customer.TenantId, customer.Name }).IsUnique();
        });

        modelBuilder.Entity<Order>(entity =>
        {
            ConfigureEntity(entity, "orders");
            entity.Property(order => order.Code).HasMaxLength(32).IsRequired();
            entity.Property(order => order.Amount).HasPrecision(18, 2);
            entity.Property(order => order.Status).HasConversion<string>();
            entity.HasIndex(order => new { order.TenantId, order.Code }).IsUnique();
            entity.HasOne(order => order.Customer).WithMany(customer => customer.Orders).HasForeignKey(order => order.CustomerId);
        });

        modelBuilder.Entity<Category>(entity =>
        {
            ConfigureEntity(entity, "categories");
            entity.Property(category => category.Name).HasMaxLength(64).IsRequired();
            entity.Property(category => category.Number).HasMaxLength(32).IsRequired();
            entity.HasIndex(category => new { category.TenantId, category.Number }).IsUnique();
            // 自引用外键不用数据库级级联（SQL Server 报多级级联/环），对齐宿主：ClientSetNull，由应用把子节点 ParentId 置空。
            entity.HasOne(category => category.Parent)
                .WithMany(category => category.Children)
                .HasForeignKey(category => category.ParentId)
                .OnDelete(DeleteBehavior.ClientSetNull);
        });
    }

    /// <summary>宿主式实体默认配置：主键、乐观锁、UTC 转换、软删与租户过滤器。</summary>
    private void ConfigureEntity<TEntity>(EntityTypeBuilder<TEntity> entity, string tableName)
        where TEntity : EntityBase
    {
        entity.ToTable(tableName);
        entity.HasKey(item => item.Id);
        entity.Property(item => item.Id).ValueGeneratedNever();
        entity.Property(item => item.Version).IsConcurrencyToken().ValueGeneratedNever();
        entity.Property(item => item.CreatedAt).HasConversion(UtcConverter);
        entity.Property(item => item.UpdatedAt).HasConversion(NullableUtcConverter);

        // 与宿主一致的具名过滤器（可用 IgnoreQueryFilters("IsDeleted") 单独关闭）。
        entity.HasQueryFilter("IsDeleted", item => !item.IsDeleted);
        entity.HasQueryFilter("TenantId", item => item.TenantId == TenantId);
    }
}
