using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 表达式兼容矩阵（把“实测结论”固化为用例）：谓词/投影里的**常见表达式与 CLR 方法**
/// 哪些能跑、哪些明确不支持。支持与不支持都写清楚（README《表达式兼容矩阵》同源）。
/// </summary>
public class SqlSugarExpressionMatrixTests
{
    /// <summary>已支持的形状：逐项断言结果正确（种子：abc/25/5/2026-10-09/Active；xyz/30/null/2026-10-10/Disabled）。</summary>
    [Fact]
    public async Task 表达式矩阵_已支持的形状结果正确()
    {
        using var database = new ExprDatabase();
        await using var context = database.CreateContext();

        var cases = new (string Name, Func<Task<int>> Run, int Expected)[]
        {
            ("StartsWith", () => context.Rows.CountAsync(x => x.Name!.StartsWith("a")), 1),            ("EndsWith", () => context.Rows.CountAsync(x => x.Name!.EndsWith("c")), 1),
            ("Contains(字符串)", () => context.Rows.CountAsync(x => x.Name!.Contains("b")), 1),
            ("Replace", () => context.Rows.CountAsync(x => x.Name!.Replace("a", "z") == "zbc"), 1),
            ("Substring", () => context.Rows.CountAsync(x => x.Name!.Substring(1, 2) == "bc"), 1),
            ("ToLower", () => context.Rows.CountAsync(x => x.Name!.ToLower() == "abc"), 1),
            ("ToUpper", () => context.Rows.CountAsync(x => x.Name!.ToUpper() == "ABC"), 1),
            ("string.Equals", () => context.Rows.CountAsync(x => string.Equals(x.Name, "abc")), 1),
            ("== null", () => context.Rows.CountAsync(x => x.NullableAge == null), 1),
            ("!= null", () => context.Rows.CountAsync(x => x.Name != null), 2),
            ("HasValue/.Value", () => context.Rows.CountAsync(x => x.NullableAge.HasValue && x.NullableAge!.Value > 4), 1),
            ("?? 合并", () => context.Rows.CountAsync(x => (x.NullableAge ?? 0) > 4), 1),
            ("?: 条件", () => context.Rows.CountAsync(x => (x.Age > 20 ? "big" : "small") == "big"), 2),
            ("Date.Year/Month/Day", () => context.Rows.CountAsync(x => x.Created.Year == 2026 && x.Created.Month == 10 && x.Created.Day == 9), 1),
            ("DateTime.AddDays", () => context.Rows.CountAsync(x => x.Created.AddDays(1) > new DateTime(2026, 10, 9)), 2),
            ("DateTime 比较", () => context.Rows.CountAsync(x => x.Created >= new DateTime(2026, 1, 1)), 2),
            ("算术 + - * / %", () => context.Rows.CountAsync(x => x.Age % 2 == 0 && x.Age / 2 > 10 && x.Age * 2 > 40 && x.Age - 1 > 20), 1),
            ("数值转换 (long)", () => context.Rows.CountAsync(x => (long)x.Age > 20), 2),
            ("枚举比较", () => context.Rows.CountAsync(x => x.Status == ExprStatus.Active), 1),
            ("本地集合 Contains", () => LocalCollectionContains(context), 2),
            ("匿名类型复合投影", () => AnonymousProjection(context), 2),
            ("string.Trim().Length", () => context.Rows.CountAsync(x => x.Name!.Trim().Length == 3), 2),
            ("Math.Abs", () => context.Rows.CountAsync(x => Math.Abs(x.Age - 25) > 1), 1),
        };

        foreach (var (name, run, expected) in cases)
        {
            Assert.Equal(expected, await run());
        }
    }

    /// <summary>不支持的形状：必须**明确报错**（不静默给错结果）。目前无已知项；保留此用例以便后续新增。</summary>
    [Fact]
    public async Task 表达式矩阵_未支持的形状_明确报错()
    {
        using var database = new ExprDatabase();
        await using var context = database.CreateContext();

        // 占位：当前表达式矩阵内的项已全部支持（原 `x.Trim().Length`、`Math.Abs` 已实现）。
        await Task.CompletedTask;
        Assert.True(context.Rows.Any());
    }

    private static Task<int> LocalCollectionContains(ExprDbContext context)
    {
        var ages = new[] { 25, 30 };
        return context.Rows.CountAsync(x => ages.Contains(x.Age));
    }

    private static async Task<int> AnonymousProjection(ExprDbContext context)
        => (await context.Rows.Select(x => new { x.Id, x.Name }).ToListAsync()).Count;

    private sealed class ExprDatabase : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"wta-sugar-expr-{Guid.NewGuid():N}.db");

        public ExprDatabase()
        {
            SqliteConnection.ClearAllPools();
            using (var context = CreateContext())
            {
                context.Database.EnsureCreated();
            }

            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={_path}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true
            });
            client.Ado.ExecuteCommand("INSERT INTO expr_rows (Id, Name, Age, NullableAge, Created, Status) VALUES (1, 'abc', 25, 5, '2026-10-09 00:00:00', 1)");
            client.Ado.ExecuteCommand("INSERT INTO expr_rows (Id, Name, Age, NullableAge, Created, Status) VALUES (2, 'xyz', 30, NULL, '2026-10-10 00:00:00', 0)");
        }

        public ExprDbContext CreateContext()
            => new(new DbContextOptionsBuilder<ExprDbContext>().UseSqlSugar($"Data Source={_path}").Options);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(_path); } catch { }
        }
    }
}

public enum ExprStatus
{
    Disabled = 0,
    Active = 1,
}

[System.ComponentModel.DataAnnotations.Schema.Table("expr_rows")]
public class ExprRow
{
    public int Id { get; set; }

    public string? Name { get; set; }

    public int Age { get; set; }

    public int? NullableAge { get; set; }

    public DateTime Created { get; set; }

    public ExprStatus Status { get; set; }
}

public class ExprDbContext(DbContextOptions<ExprDbContext> options) : DbContext(options)
{
    public DbSet<ExprRow> Rows => Set<ExprRow>();
}
