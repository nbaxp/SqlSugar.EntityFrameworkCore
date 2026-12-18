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
    public async Task 可空转换列_直接读库_Kind为Utc()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            // 用 ADO.NET 直接写入 UTC 文本，绕开写入路径：本用例只验证读侧的 provider 值回转换。
            using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText =
                    "INSERT INTO converted_orders (Status, CreatedAt, ShippedAt, Amount, Title) " +
                    "VALUES ('Paid', '2026-01-01 00:00:00', '2026-01-01 01:30:00', 1.0, 'raw')";
                command.ExecuteNonQuery();
            }

            await using var context = new ConversionDbContext(options);
            var order = await context.Orders.SingleAsync();

            // 可空转换列的 ProviderClrType 是 DateTime?，而装箱值是 DateTime；
            // 未按 Nullable.GetUnderlyingType 判断时会整列跳过回转换，Kind 停在 Unspecified。
            Assert.NotNull(order.ShippedAt);
            Assert.Equal(DateTimeKind.Utc, order.ShippedAt.Value.Kind);
            Assert.Equal(new DateTime(2026, 1, 1, 1, 30, 0), order.ShippedAt.Value);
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

            // 写入侧：落库的必须是本地时间的 UTC 等价（断言正确值，不依赖运行机器时区）
            var raw = QueryScalar(databasePath, "SELECT CreatedAt FROM converted_orders LIMIT 1");
            Assert.NotNull(raw);
            Assert.Equal(expectedUtc.ToString("yyyy-MM-dd HH:mm:ss"), raw);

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

    [Fact]
    public async Task 更新非枚举转换列_落库为转换后的值()
    {
        var (databasePath, options) = CreateTaggedDatabase();
        try
        {
            int id;
            await using (var context = new TaggedDbContext(options))
            {
                var record = new TaggedRecord { Tag = "alpha" };
                context.Records.Add(record);
                await context.SaveChangesAsync();
                id = record.Id;
            }

            Assert.Equal("v:alpha", QueryScalar(databasePath, "SELECT Tag FROM tagged_records LIMIT 1"));

            await using (var context = new TaggedDbContext(options))
            {
                var record = await context.Records.SingleAsync(item => item.Id == id);
                record.Tag = "beta";
                Assert.Equal(1, await context.SaveChangesAsync());
            }

            // 更新路径必须与插入路径一样经转换器（否则落库的是模型值 "beta"）。
            Assert.Equal("v:beta", QueryScalar(databasePath, "SELECT Tag FROM tagged_records LIMIT 1"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 同一行同时改转换列与普通列_两者都落库()
    {
        var (databasePath, options) = CreateTaggedDatabase();
        try
        {
            int id;
            await using (var context = new TaggedDbContext(options))
            {
                var record = new TaggedRecord { Tag = "alpha", Note = "n1" };
                context.Records.Add(record);
                await context.SaveChangesAsync();
                id = record.Id;
            }

            await using (var context = new TaggedDbContext(options))
            {
                var record = await context.Records.SingleAsync(item => item.Id == id);
                record.Tag = "beta";
                record.Note = "n2";
                record.Version += 1;
                Assert.Equal(1, await context.SaveChangesAsync());
            }

            await using (var verify = new TaggedDbContext(options))
            {
                var stored = await verify.Records.SingleAsync(item => item.Id == id);
                Assert.Equal("beta", stored.Tag);
                Assert.Equal("n2", stored.Note);
            }

            // 转换列仍必须经转换器落库（SqlSugar 禁止“实体更新 + SetColumns”混用，故转换列走单独一条 UPDATE）。
            Assert.Equal("v:beta", QueryScalar(databasePath, "SELECT Tag FROM tagged_records LIMIT 1"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 只有转换列且带并发令牌_单条更新()
    {
        var (databasePath, options) = CreateTaggedDatabase();
        try
        {
            int id;
            await using (var context = new TaggedDbContext(options))
            {
                var record = new TaggedRecord { Tag = "alpha", Note = "n1" };
                context.Records.Add(record);
                await context.SaveChangesAsync();
                id = record.Id;
            }

            await using (var context = new TaggedDbContext(options))
            {
                var record = await context.Records.SingleAsync(item => item.Id == id);
                record.Tag = "beta";
                Assert.Equal(1, await context.SaveChangesAsync());
            }

            await using (var verify = new TaggedDbContext(options))
            {
                var stored = await verify.Records.SingleAsync(item => item.Id == id);
                Assert.Equal("beta", stored.Tag);
                Assert.Equal(0, stored.Version);
            }

            // 只有转换列时仍是单条 UPDATE，并发令牌用原值定位（不能因拆分路径而失效）。
            Assert.Equal("v:beta", QueryScalar(databasePath, "SELECT Tag FROM tagged_records LIMIT 1"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 转换列更新失败时普通列回滚()
    {
        var (databasePath, options) = CreateTaggedDatabase();
        try
        {
            int id;
            await using (var context = new TaggedDbContext(options))
            {
                var record = new TaggedRecord { Tag = "alpha", Note = "n1" };
                context.Records.Add(record);
                await context.SaveChangesAsync();
                id = record.Id;
            }

            // 让第二条（转换列）UPDATE 失败：第一条已写 Note/Version，必须随事务一起回滚。
            ExecuteNonQuery(databasePath, """
                CREATE TRIGGER fail_converted_update
                BEFORE UPDATE OF Tag ON tagged_records
                WHEN NEW.Tag = 'v:beta'
                BEGIN
                    SELECT RAISE(ABORT, 'second update failed');
                END;
                """);

            await using (var context = new TaggedDbContext(options))
            {
                var record = await context.Records.SingleAsync(item => item.Id == id);
                record.Tag = "beta";
                record.Note = "n2";
                record.Version += 1;
                var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
                Assert.Contains("second update failed", exception.ToString(), StringComparison.Ordinal);
            }

            Assert.Equal("v:alpha", QueryScalar(databasePath, "SELECT Tag FROM tagged_records LIMIT 1"));
            Assert.Equal("n1", QueryScalar(databasePath, "SELECT Note FROM tagged_records LIMIT 1"));
            Assert.Equal("0", QueryScalar(databasePath, "SELECT Version FROM tagged_records LIMIT 1"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 插入转换列补写失败时插入行回滚()
    {
        var (databasePath, options) = CreateTaggedDatabase();
        try
        {
            // 插入先写模型值 "alpha"，补写 UPDATE 才会写 "v:alpha"；让补写失败以验证整行回滚。
            ExecuteNonQuery(databasePath, """
                CREATE TRIGGER fail_insert_conversion
                BEFORE UPDATE OF Tag ON tagged_records
                WHEN NEW.Tag = 'v:alpha'
                BEGIN
                    SELECT RAISE(ABORT, 'insert conversion failed');
                END;
                """);

            await using (var context = new TaggedDbContext(options))
            {
                context.Records.Add(new TaggedRecord { Tag = "alpha" });
                var exception = await Assert.ThrowsAnyAsync<Exception>(() => context.SaveChangesAsync());
                Assert.Contains("insert conversion failed", exception.ToString(), StringComparison.Ordinal);
            }

            Assert.Equal("0", QueryScalar(databasePath, "SELECT COUNT(*) FROM tagged_records"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 转换列置空_落库为NULL()
    {
        var (databasePath, options) = CreateTaggedDatabase();
        try
        {
            int id;
            await using (var context = new TaggedDbContext(options))
            {
                var record = new TaggedRecord { Tag = "alpha", Note = "n1" };
                context.Records.Add(record);
                await context.SaveChangesAsync();
                id = record.Id;
            }

            await using (var context = new TaggedDbContext(options))
            {
                var record = await context.Records.SingleAsync(item => item.Id == id);
                record.Tag = null;
                record.Note = null;
                Assert.Equal(1, await context.SaveChangesAsync());
            }

            // 转换后为 null 的列必须走实体更新（SetColumns(name, null) 在 PostgreSQL 上会被定型成 text）。
            Assert.Null(QueryScalar(databasePath, "SELECT Tag FROM tagged_records LIMIT 1"));
            Assert.Null(QueryScalar(databasePath, "SELECT Note FROM tagged_records LIMIT 1"));

            await using (var verify = new TaggedDbContext(options))
            {
                var stored = await verify.Records.SingleAsync(item => item.Id == id);
                Assert.Null(stored.Note);
                Assert.Null(stored.Tag);
            }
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

    private static (string DatabasePath, DbContextOptions<TaggedDbContext> Options) CreateTaggedDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-conv-tagged-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<TaggedDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using var context = new TaggedDbContext(options);
        context.Database.EnsureCreated();

        return (databasePath, options);
    }

    private static void ExecuteNonQuery(string databasePath, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static string? QueryScalar(string databasePath, string sql)
    {
        // 用 ADO.NET 直连而不是 SqlSugar 的 Ado.GetString：后者把 DBNull 也返回成 ""，无法区分 NULL 与空串。
        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToString(value);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}

/// <summary>D3 用实体：只含一个**确定性**值转换列（不依赖机器时区）。</summary>
[System.ComponentModel.DataAnnotations.Schema.Table("tagged_records")]
public class TaggedRecord
{
    public int Id { get; set; }

    /// <summary>模型值 → provider 值：写入时加 <c>v:</c> 前缀；可为 null（用于验证 null 仍走实体更新）。</summary>
    public string? Tag { get; set; }

    /// <summary>普通列（无转换器）：与转换列同一行更新时，两者都必须落库。可空列不给初始值——SqlSugar 对 DBNull 不赋值，初值会掩盖 NULL。</summary>
    public string? Note { get; set; }

    /// <summary>并发令牌：两条 UPDATE 时第一条就会改掉它，第二条必须用当前值定位。</summary>
    public int Version { get; set; }
}

/// <summary>D3 用上下文：<see cref="TaggedRecord.Tag" /> 配置 <c>HasConversion</c>（加/去前缀）。</summary>
public sealed class TaggedDbContext(DbContextOptions<TaggedDbContext> options) : DbContext(options)
{
    public DbSet<TaggedRecord> Records => Set<TaggedRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<TaggedRecord>(builder =>
        {
            builder.Property(record => record.Tag).HasConversion(
                value => value == null ? null : "v:" + value,
                value => value == null ? null : value.Substring(2));
            builder.Property(record => record.Version).IsConcurrencyToken();
        });
}
