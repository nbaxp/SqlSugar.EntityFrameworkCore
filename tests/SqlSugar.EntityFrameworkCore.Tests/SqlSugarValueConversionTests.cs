using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>EF 值转换（HasConversion）在 SqlSugar 侧的读写与建表验证。</summary>
public class SqlSugarValueConversionTests
{
    [Fact]
    public async Task 枚举按转换器以字符串存储并读回()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new ConversionDbContext(options))
            {
                context.Orders.Add(new ConvertedOrder
                {
                    Title = "O1",
                    Status = OrderStatus.Paid,
                    Amount = 12.34m,
                    CreatedAt = DateTime.UtcNow
                });
                await context.SaveChangesAsync();
            }

            // 物理存储必须是字符串（EF 语义），而不是数字
            var stored = QueryScalar(databasePath, "SELECT Status FROM converted_orders LIMIT 1");
            Assert.Equal("Paid", stored);

            await using (var context = new ConversionDbContext(options))
            {
                var order = await context.Orders.SingleAsync();
                Assert.Equal(OrderStatus.Paid, order.Status);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 插入枚举_一步写入_只发一条命令()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ConversionDbContext(options);
            var before = SqlSugarClientProvider.SqlLogHookInvocations;

            context.Orders.Add(new ConvertedOrder
            {
                Title = "A",
                Status = OrderStatus.Paid,
                Amount = 1m,
                CreatedAt = DateTime.UtcNow // 已是 UTC：转换后与原值相同
            });
            await context.SaveChangesAsync();

            // 枚举已由 SqlSugar 直写字符串、DateTime 无需转换 -> 插入**一条 SQL**，没有事后的补写 UPDATE。
            Assert.Equal(1, SqlSugarClientProvider.SqlLogHookInvocations - before);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 按枚举过滤走转换后的字符串()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new ConversionDbContext(options))
            {
                context.Orders.AddRange(
                    new ConvertedOrder { Title = "A", Status = OrderStatus.New, Amount = 1m, CreatedAt = DateTime.UtcNow },
                    new ConvertedOrder { Title = "B", Status = OrderStatus.Paid, Amount = 1m, CreatedAt = DateTime.UtcNow });
                await context.SaveChangesAsync();
            }

            await using (var context = new ConversionDbContext(options))
            {
                // 列是文本，参数必须也是“转换后的字符串”（转成整型参数在 SQLite 上会静默返回空、在 PostgreSQL 上直接报 42883）。
                var paid = await context.Orders.Where(order => order.Status == OrderStatus.Paid).ToListAsync();
                Assert.Single(paid);
                Assert.Equal("B", paid[0].Title);

                var shipped = await context.Orders.Where(order => order.Status == OrderStatus.Shipped).ToListAsync();
                Assert.Empty(shipped);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 按枚举集合过滤()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new ConversionDbContext(options))
            {
                context.Orders.AddRange(
                    new ConvertedOrder { Title = "A", Status = OrderStatus.New, Amount = 1m, CreatedAt = DateTime.UtcNow },
                    new ConvertedOrder { Title = "B", Status = OrderStatus.Paid, Amount = 1m, CreatedAt = DateTime.UtcNow },
                    new ConvertedOrder { Title = "C", Status = OrderStatus.Shipped, Amount = 1m, CreatedAt = DateTime.UtcNow });
                await context.SaveChangesAsync();
            }

            await using (var context = new ConversionDbContext(options))
            {
                var statuses = new[] { OrderStatus.Paid, OrderStatus.Shipped };
                var matched = await context.Orders.Where(order => statuses.Contains(order.Status)).ToListAsync();
                Assert.Equal(2, matched.Count);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 同步新增_可空转换列为null_不报错()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new ConversionDbContext(options))
            {
                context.Orders.Add(new ConvertedOrder
                {
                    Title = "A",
                    Status = OrderStatus.New,
                    Amount = 1m,
                    CreatedAt = DateTime.UtcNow,
                    ShippedAt = null
                });
                context.SaveChanges(); // 同步写入路径（转换列补写不得因 null 而报错）
            }

            await using (var context = new ConversionDbContext(options))
            {
                var order = await context.Orders.SingleAsync();
                Assert.Null(order.ShippedAt);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 更新也走值转换()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new ConversionDbContext(options))
            {
                context.Orders.Add(new ConvertedOrder
                {
                    Title = "O1",
                    Status = OrderStatus.New,
                    Amount = 1m,
                    CreatedAt = DateTime.UtcNow
                });
                await context.SaveChangesAsync();
            }

            await using (var context = new ConversionDbContext(options))
            {
                var order = await context.Orders.SingleAsync();
                order.Status = OrderStatus.Shipped;
                await context.SaveChangesAsync();
            }

            Assert.Equal("Shipped", QueryScalar(databasePath, "SELECT Status FROM converted_orders LIMIT 1"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task DateTime按UTC存储并带着Kind读回()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var local = new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Local);
            var expectedUtc = local.ToUniversalTime();

            await using (var context = new ConversionDbContext(options))
            {
                context.Orders.Add(new ConvertedOrder
                {
                    Title = "O1",
                    Status = OrderStatus.New,
                    Amount = 1m,
                    CreatedAt = local
                });
                await context.SaveChangesAsync();
            }

            // 写入侧：落库的是 UTC 时间（本地 08:00 若未转换，将存成 08:00:00）
            var raw = QueryScalar(databasePath, "SELECT CreatedAt FROM converted_orders LIMIT 1");
            Assert.NotNull(raw);
            Assert.Contains(expectedUtc.ToString("yyyy-MM-dd"), raw);
            Assert.DoesNotContain("08:00:00", raw);

            // 读取侧：Kind 为 Utc，且等于 UTC 瞬间
            await using (var context = new ConversionDbContext(options))
            {
                var order = await context.Orders.SingleAsync();
                Assert.Equal(DateTimeKind.Utc, order.CreatedAt.Kind);
                Assert.Equal(expectedUtc, order.CreatedAt);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void 枚举转换列类型落到建表语句()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var ddl = QueryScalar(databasePath, "SELECT sql FROM sqlite_master WHERE name = 'converted_orders'");
            Assert.NotNull(ddl);

            // 枚举转字符串 → 列类型为 text/varchar，而不是 integer
            var status = System.Text.RegularExpressions.Regex.Match(ddl!, "\"Status\"[^,]*").Value;
            Assert.True(
                status.Contains("text", StringComparison.OrdinalIgnoreCase) || status.Contains("varchar", StringComparison.OrdinalIgnoreCase),
                status);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<ConversionDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-conv-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ConversionDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using var context = new ConversionDbContext(options);
        context.Database.EnsureCreated();

        return (databasePath, options);
    }

    private static string? QueryScalar(string databasePath, string sql)
    {
        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        return client.Ado.GetString(sql);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
