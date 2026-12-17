using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 宽模型上下文：一次建表覆盖自增主键、复合主键、外键、唯一索引、精度、枚举、不限长文本与可空列。
/// </summary>
public class WideModelDbContext(DbContextOptions<WideModelDbContext> options) : DbContext(options)
{
    public DbSet<WideOrder> Orders => Set<WideOrder>();

    public DbSet<WideOrderItem> Items => Set<WideOrderItem>();

    public DbSet<WideAudit> Audits => Set<WideAudit>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<WideOrder>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedOnAdd();
            b.Property(x => x.Code).HasMaxLength(32).IsRequired();
            b.Property(x => x.Note).HasMaxLength(-1);
            b.Property(x => x.Amount).HasPrecision(18, 4);
            b.HasIndex(x => new { x.TenantId, x.Code }).IsUnique();
        });

        modelBuilder.Entity<WideOrderItem>(b =>
        {
            b.HasKey(x => new { x.OrderId, x.LineNo });
            b.Property(x => x.Product).HasMaxLength(64).IsRequired();
            b.HasOne(x => x.Order).WithMany(x => x.Items).HasForeignKey(x => x.OrderId);
        });

        modelBuilder.Entity<WideAudit>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.Message).HasMaxLength(-1);
            b.HasOne(x => x.Order).WithMany(x => x.Audits).HasForeignKey(x => x.OrderId);
        });
    }
}
