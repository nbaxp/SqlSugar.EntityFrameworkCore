using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// <c>decimal</c> 与 EFCore.Sqlite 的对照（同一数据、同一形状）：
/// <list type="bullet">
/// <item>常规值：往返 / 比较 / 排序 / 聚合**完全一致**。</item>
/// <item>超大值（&gt;15 位有效数字）：**我们丢精度**（SqlSugar 默认 decimal → NUMERIC 亲和 → REAL；EF 用 TEXT 精确）。</item>
/// </list>
/// 我们保持 SqlSugar 默认映射，**不做**"TEXT + 数值排序规则"的完整对齐（那属数据库特定代码）；
/// 差异见 README 已知限制 #18。
/// </summary>
public class SqlSugarDecimalParityTests
{
    [Fact]
    public async Task decimal_常规值_与EF完全一致()
    {
        var sugar = await Run(useEf: false, 1.5m, 2.25m, 123.45m);
        var ef = await Run(useEf: true, 1.5m, 2.25m, 123.45m);

        Assert.Equal(ef.RoundTrip, sugar.RoundTrip);
        Assert.Equal(ef.Greater, sugar.Greater);
        Assert.Equal(ef.Ordered, sugar.Ordered);
        Assert.Equal(ef.Sum, sugar.Sum);
    }

    [Fact]
    public async Task decimal_超大值_我们丢精度_特征化()
    {
        const decimal huge = 1234567890123456.78m;
        var sugar = await Run(useEf: false, huge);
        var ef = await Run(useEf: true, huge);

        Assert.Equal([huge], ef.RoundTrip);        // EF 精确
        Assert.NotEqual([huge], sugar.RoundTrip);  // 我们丢精度
        Assert.NotEqual(ef.Sum, sugar.Sum);        // 聚合同样
    }

    private static async Task<(List<decimal> RoundTrip, List<decimal> Greater, List<decimal> Ordered, decimal Sum)> Run(bool useEf, params decimal[] values)
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-dec-parity-{Guid.NewGuid():N}.db");
        try
        {
            var builder = new DbContextOptionsBuilder<ConversionDbContext>();
            var options = (useEf
                ? builder.UseSqlite($"Data Source={databasePath}")
                : builder.UseSqlSugar($"Data Source={databasePath}")).Options;

            await using (var context = new ConversionDbContext(options))
            {
                context.Database.EnsureCreated();
                context.Orders.AddRange(values.Select(value => new ConvertedOrder
                {
                    Title = value.ToString(),
                    Amount = value,
                    Status = default,
                    CreatedAt = DateTime.UtcNow,
                }));
                await context.SaveChangesAsync();
            }

            await using (var context = new ConversionDbContext(options))
            {
                var roundTrip = await context.Orders.AsNoTracking().OrderBy(order => order.Id).Select(order => order.Amount).ToListAsync();
                var greater = await context.Orders.AsNoTracking().Where(order => order.Amount > 100m).Select(order => order.Amount).ToListAsync();
                var ordered = await context.Orders.AsNoTracking().OrderBy(order => order.Amount).Select(order => order.Amount).ToListAsync();
                var sum = await context.Orders.SumAsync(order => order.Amount);
                return (roundTrip, greater, ordered, sum);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
