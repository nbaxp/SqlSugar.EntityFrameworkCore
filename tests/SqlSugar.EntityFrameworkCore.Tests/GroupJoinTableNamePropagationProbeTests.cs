using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>跨上下文判别探针外层实体（无 [Table]，表名仅由各 DbContext 的 ToTable 决定）。</summary>
public class GjtOuter
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<GjtInner> Inners { get; set; } = [];
}

/// <summary>跨上下文判别探针内层实体。</summary>
public class GjtInner
{
    public int Id { get; set; }

    public int OuterId { get; set; }
}

/// <summary>跨上下文判别探针基类：同一 CLR 实体类型，A/B 两个上下文映射到不同物理表。</summary>
public abstract class GjtDbContextBase(DbContextOptions options) : DbContext(options)
{
    public DbSet<GjtOuter> Outers => Set<GjtOuter>();

    public DbSet<GjtInner> Inners => Set<GjtInner>();

    protected abstract string OuterTableName { get; }

    protected abstract string InnerTableName { get; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<GjtOuter>().ToTable(OuterTableName);
        modelBuilder.Entity<GjtOuter>()
            .HasMany(o => o.Inners)
            .WithOne()
            .HasForeignKey(i => i.OuterId);
        modelBuilder.Entity<GjtInner>().ToTable(InnerTableName);
    }
}

/// <summary>上下文 A：gjt_a_outer / gjt_a_inner（先查询，占用 EntityNameService 全局缓存）。</summary>
public sealed class GjtDbContextA(DbContextOptions<GjtDbContextA> options) : GjtDbContextBase(options)
{
    protected override string OuterTableName => "gjt_a_outer";

    protected override string InnerTableName => "gjt_a_inner";
}

/// <summary>上下文 B：gjt_b_outer / gjt_b_inner（后查询，判别 AS 是否按当前上下文生效）。</summary>
public sealed class GjtDbContextB(DbContextOptions<GjtDbContextB> options) : GjtDbContextBase(options)
{
    protected override string OuterTableName => "gjt_b_outer";

    protected override string InnerTableName => "gjt_b_inner";
}

/// <summary>GroupJoin AS 探针主表（默认表名 gjp_outer）。</summary>
[Table("gjp_outer")]
public class GjpOuter
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<GjpInner> Inners { get; set; } = [];
}

/// <summary>GroupJoin AS 探针内侧表（显式 ToTable("gjp_inner_renamed")）。</summary>
[Table("gjp_inner_renamed")]
public class GjpInner
{
    public int Id { get; set; }

    public int OuterId { get; set; }

    public string Label { get; set; } = string.Empty;
}

public class GjpDbContext(DbContextOptions<GjpDbContext> options) : DbContext(options)
{
    public DbSet<GjpOuter> Outers => Set<GjpOuter>();

    public DbSet<GjpInner> Inners => Set<GjpInner>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<GjpOuter>()
            .HasMany(o => o.Inners)
            .WithOne()
            .HasForeignKey(i => i.OuterId);
    }
}

/// <summary>
/// 【探针】验证 <c>GroupJoin</c> 标量子查询下推后，子查询在表达式层<b>显式 AS 到 EF 模型表名</b>
/// （<c>GetTableName()</c>，覆盖 <c>[Table]</c> 特性与约定层前缀），不再依赖
/// <c>EntityNameService</c> 按 CLR 类型的全局缓存。
/// <para>
/// 背景：SqlSugarGroupJoinRewriter 改写 GroupJoin 时经
/// <c>SqlSugarSubqueryRewriter.CreateSubquery(innerType, predicate, tableName)</c> 构造
/// <c>SqlFunc.Subqueryable&lt;T&gt;().AS(tableName)</c>，表名随查询表达式传递（查询级状态），
/// 同一实体类型在不同 DbContext 下可映射到不同物理表。
/// </para>
/// <para>
/// 判别方式：同一 CLR 实体类型先被上下文 A 查询（EntityNameService 全局缓存被 A 占用），
/// 再用上下文 B 查询——若 AS 生效则子查询用 B 的表名；若失效则回落到 A 缓存的表名。
/// </para>
/// <para>
/// 残留限制：建表路径（<c>CodeFirst.InitTables</c>）仍走 EntityNameService，同 CLR 类型跨上下文
/// 建第二张表会建成第一张的名字——本测试 B 上下文用 raw SQL 建表绕开该路径。
/// </para>
/// </summary>
public class GroupJoinTableNamePropagationProbeTests
{
    [Fact]
    public async Task GroupJoin_同一实体类型_跨上下文不同表名_子查询按当前上下文取表名()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-gjt-cross-{Guid.NewGuid():N}.db");

        try
        {
            // ── 上下文 A：建表 + 触发一次 GroupJoin 查询（EntityNameService 全局缓存被 A 占用）──
            var logsA = new List<string>();
            var optionsA = new DbContextOptionsBuilder<GjtDbContextA>()
                .UseSqlSugar($"Data Source={databasePath}")
                .UseLoggerFactory(new CollectingLoggerFactory(logsA))
                .Options;

            using (var context = new GjtDbContextA(optionsA))
            {
                context.Database.EnsureCreated();
            }

            using (var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = global::SqlSugar.DbType.Sqlite,
                IsAutoCloseConnection = true,
            }))
            {
                client.Ado.ExecuteCommand("INSERT INTO gjt_a_outer (Id, Name) VALUES (1, 'o1')");
                client.Ado.ExecuteCommand("INSERT INTO gjt_a_inner (Id, OuterId) VALUES (1, 1)");
                client.Ado.ExecuteCommand("INSERT INTO gjt_a_inner (Id, OuterId) VALUES (2, 1)");
            }

            await using (var context = new GjtDbContextA(optionsA))
            {
                var rows = await context.Outers
                    .GroupJoin(
                        context.Inners,
                        o => o.Id,
                        i => i.OuterId,
                        (o, g) => new { o.Name, Count = g.Count() })
                    .ToListAsync();
                Assert.Single(rows);
                Assert.Equal(2, rows[0].Count);
            }

            // ── 上下文 B：raw SQL 建表（绕开建表路径的全局缓存残留）→ GroupJoin 查询 ──
            var logsB = new List<string>();
            var optionsB = new DbContextOptionsBuilder<GjtDbContextB>()
                .UseSqlSugar($"Data Source={databasePath}")
                .UseLoggerFactory(new CollectingLoggerFactory(logsB))
                .Options;

            using (var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = global::SqlSugar.DbType.Sqlite,
                IsAutoCloseConnection = true,
            }))
            {
                client.Ado.ExecuteCommand("CREATE TABLE gjt_b_outer (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL)");
                client.Ado.ExecuteCommand("CREATE TABLE gjt_b_inner (Id INTEGER PRIMARY KEY, OuterId INTEGER NOT NULL)");
                client.Ado.ExecuteCommand("INSERT INTO gjt_b_outer (Id, Name) VALUES (1, 'o1')");
                client.Ado.ExecuteCommand("INSERT INTO gjt_b_inner (Id, OuterId) VALUES (1, 1)");
            }

            logsB.Clear();

            await using (var context = new GjtDbContextB(optionsB))
            {
                var rows = await context.Outers
                    .GroupJoin(
                        context.Inners,
                        o => o.Id,
                        i => i.OuterId,
                        (o, g) => new { o.Name, Count = g.Count() })
                    .ToListAsync();

                // 行为判别：B 表 o1 只有 1 条（若误用 A 缓存表名会查到 2 条）
                Assert.Single(rows);
                Assert.Equal(1, rows[0].Count);

                // SQL 判别：子查询用 B 的表名，不出现 A 的表名（缓存污染痕迹）
                var sql = logsB.FirstOrDefault(sql => sql.Contains("gjt_b_inner"));
                Assert.True(sql is not null,
                    $"子查询 SQL 应使用 B 上下文的表名 gjt_b_inner。实际日志：{string.Join(" | ", logsB)}");
                Assert.DoesNotContain("gjt_a_inner", sql);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    [Fact]
    public async Task GroupJoin_子查询表名来自EF模型ToTable配置()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new GjpDbContext(options);

            var rows = await context.Outers
                .GroupJoin(
                    context.Inners,
                    o => o.Id,
                    i => i.OuterId,
                    (o, g) => new { o.Name, Count = g.Count() })
                .ToListAsync();

            // 行为验证：gjp_inner_renamed 含 o1 的 2 条、o2 的 0 条
            Assert.Equal(2, rows.Count);
            Assert.Equal(2, rows.Single(r => r.Name == "o1").Count);
            Assert.Equal(0, rows.Single(r => r.Name == "o2").Count);

            // SQL 验证：GroupJoin 下推为单条 SELECT，子查询用 ToTable 配置的表名 gjp_inner_renamed
            var selects = logs.Count(sql => sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs)}");

            var sql = logs.FirstOrDefault(sql => sql.Contains("gjp_inner_renamed"));
            Assert.True(sql is not null,
                $"SQL 中应包含 ToTable 配置的表名 gjp_inner_renamed。实际日志：{string.Join(" | ", logs)}");
            Assert.Contains("gjp_inner_renamed", sql);
            Assert.DoesNotContain("GjpInner", sql);  // 不应出现 CLR 类型名
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<GjpDbContext> Options, List<string> Logs) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-gjp-as-{Guid.NewGuid():N}.db");

        var logs = new List<string>();
        var options = new DbContextOptionsBuilder<GjpDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .UseLoggerFactory(new CollectingLoggerFactory(logs))
            .Options;

        using (var context = new GjpDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true,
        });
        client.Ado.ExecuteCommand("INSERT INTO gjp_outer (Id, Name) VALUES (1, 'o1')");
        client.Ado.ExecuteCommand("INSERT INTO gjp_outer (Id, Name) VALUES (2, 'o2')");
        client.Ado.ExecuteCommand("INSERT INTO gjp_inner_renamed (Id, OuterId, Label) VALUES (1, 1, 'a')");
        client.Ado.ExecuteCommand("INSERT INTO gjp_inner_renamed (Id, OuterId, Label) VALUES (2, 1, 'b')");

        logs.Clear();
        return (databasePath, options, logs);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            File.Delete(databasePath);
        }
        catch
        {
            // 忽略删除失败
        }
    }

    /// <summary>SQL 日志收集器（分类 = Provider 的 Database.Command）。</summary>
    private sealed class CollectingLoggerFactory(List<string> logs) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new CollectingLogger(logs, categoryName);

        public void Dispose()
        {
        }
    }

    private sealed class CollectingLogger(List<string> logs, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (categoryName == "SqlSugar.EntityFrameworkCore.Database.Command")
            {
                logs.Add(formatter(state, exception)
                    .Replace("Executing SqlSugar command: ", string.Empty, StringComparison.Ordinal)
                    .Trim());
            }
        }
    }
}
