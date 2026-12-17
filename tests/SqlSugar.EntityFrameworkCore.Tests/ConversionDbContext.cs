using Microsoft.EntityFrameworkCore;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>值转换测试用 DbContext（照搬主项目的配置方式：枚举转字符串 + DateTime 转 UTC + decimal 精度）。</summary>
public class ConversionDbContext(DbContextOptions<ConversionDbContext> options) : DbContext(options)
{
    public DbSet<ConvertedOrder> Orders => Set<ConvertedOrder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<ConvertedOrder>(builder =>
        {
            builder.Property(order => order.Status).HasConversion<string>();
            builder.Property(order => order.Amount).HasPrecision(18, 2);
            builder.Property(order => order.CreatedAt).HasConversion(
                value => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime(),
                value => DateTime.SpecifyKind(value, DateTimeKind.Utc));
            builder.Property(order => order.ShippedAt).HasConversion(
                value => value.HasValue
                    ? (value.Value.Kind == DateTimeKind.Utc ? value : value.Value.ToUniversalTime())
                    : value,
                value => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : value);
        });
}
