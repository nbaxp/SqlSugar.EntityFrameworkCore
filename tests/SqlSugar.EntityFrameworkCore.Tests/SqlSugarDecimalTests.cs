using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// <c>decimal</c> 在 SQLite 上的行为（行为基准 EFCore.Sqlite）：
/// SqlSugar 把 decimal 建为 <c>decimal</c>（SQLite **NUMERIC 亲和**）→ 存取时按 REAL(double) 处理。
/// 结果：**比较 / 排序 / 聚合的数值语义正确**，但 **&gt;15 位有效数字会丢精度**。
/// （EFCore.Sqlite 用 TEXT 精确存储，但需自定义 <c>EF_DECIMAL</c> 排序规则才能保持比较/排序——
/// 本轮实测确认"只改存储类型"会砸掉查询能力，故不改；见 README 已知限制。）
/// </summary>
public class SqlSugarDecimalTests
{
    [Fact]
    public async Task decimal_比较排序聚合_数值语义正确()
    {
        var databasePath = NewPath();
        try
        {
            await Seed(databasePath, 1.5m, 2.25m, 123.45m);

            await using var context = new ConversionDbContext(Options(databasePath));

            var greater = await context.Orders.AsNoTracking()
                .Where(order => order.Amount > 100m)
                .Select(order => order.Amount)
                .ToListAsync();
            Assert.Equal([123.45m], greater);

            var ordered = await context.Orders.AsNoTracking()
                .OrderBy(order => order.Amount)
                .Select(order => order.Amount)
                .ToListAsync();
            Assert.Equal([1.5m, 2.25m, 123.45m], ordered);

            Assert.Equal(127.2m, await context.Orders.SumAsync(order => order.Amount));
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    [Fact]
    public async Task decimal_超大精度值_受SQLite数值亲和限制_特征化()
    {
        const decimal huge = 1234567890123456.78m;
        var databasePath = NewPath();
        try
        {
            await Seed(databasePath, huge);

            await using var context = new ConversionDbContext(Options(databasePath));
            var read = await context.Orders.AsNoTracking().Select(order => order.Amount).SingleAsync();

            // 特征化：SQLite 把 decimal 存成 NUMERIC 亲和 → 转 REAL(double) → 丢精度。
            // EFCore.Sqlite 此处会返回精确的 1234567890123456.78。
            Assert.NotEqual(huge, read);
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    private static async Task Seed(string databasePath, params decimal[] amounts)
    {
        await using var context = new ConversionDbContext(Options(databasePath));
        context.Database.EnsureCreated();
        context.Orders.AddRange(amounts.Select(amount => new ConvertedOrder
        {
            Title = amount.ToString(),
            Amount = amount,
            Status = default,
            CreatedAt = DateTime.UtcNow,
        }));
        await context.SaveChangesAsync();
    }

    private static DbContextOptions<ConversionDbContext> Options(string databasePath)
        => new DbContextOptionsBuilder<ConversionDbContext>().UseSqlSugar($"Data Source={databasePath}").Options;

    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"wta-sugar-decimal-{Guid.NewGuid():N}.db");

    private static void Cleanup(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
