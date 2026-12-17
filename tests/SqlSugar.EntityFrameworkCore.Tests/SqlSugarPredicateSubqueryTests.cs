using System.Linq.Expressions;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;
using SqlSugar.EntityFrameworkCore.Query.Internal;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 谓词里的实体子查询形状：
/// <c>inner.All(pred)</c> 依语义改写为 <c>Not(inner.Any(x =&gt; !pred(x)))</c>（即 NOT EXISTS）；
/// <c>inner.Select(x =&gt; x.Prop).Contains(item)</c> 改写为 <c>Subqueryable&lt;T&gt;().Where(sub =&gt; sub.Prop == item).Any()</c>（EXISTS）。
/// 与 <c>Any</c> 复用同一套 <c>SqlSugarSubqueryRewriter</c> 机制。
/// </summary>
public class SqlSugarPredicateSubqueryTests
{
    [Fact]
    public async Task 端到端_All_筛出无匹配子项的父项()
    {
        // 语义：父项满足“所有子项的 ParentId 都不等于自己的 Id” ⇔ 该父项没有子项
        using var database = new AllDatabase();
        await using var context = database.CreateContext();

        var parents = await context.Parents
            .Where(parent => context.Children.All(child => child.ParentId != parent.Id))
            .OrderBy(parent => parent.Id)
            .ToListAsync();

        Assert.Equal(new[] { 2 }, parents.Select(p => p.Id));
    }

    [Fact]
    public async Task 端到端_All_筛出子项全部满足的父项()
    {
        // 语义：父项满足“所有子项的 ParentId 都等于自己的 Id” ⇔ 有子项且都指向自己
        using var database = new AllDatabase();
        await using var context = database.CreateContext();

        var parents = await context.Parents
            .Where(parent => context.Children.All(child => child.ParentId == parent.Id))
            .OrderBy(parent => parent.Id)
            .ToListAsync();

        Assert.Equal(new[] { 1 }, parents.Select(p => p.Id));
    }

    [Fact]
    public async Task 端到端_Contains_非单成员投影_报明确异常()
    {
        using var database = new AllDatabase();
        await using var context = database.CreateContext();

        // 投影不是“单个成员”（这里的方法调用）→ 目前不支持，
        // 应报明确的 NotSupportedException 并给出改写建议，而不是 SqlSugar 内部 NRE。
        var exception = await Assert.ThrowsAsync<NotSupportedException>(() =>
            context.Parents
                .Where(parent => context.Children.Select(child => child.ParentId.ToString()).Contains("1"))
                .ToListAsync());

        Assert.Contains("Contains", exception.Message);
        Assert.Contains("Any", exception.Message);
    }

    [Fact]
    public async Task 端到端_Contains_over_queryable()
    {
        // 语义：父项的 Id 在“所有子项的 ParentId 集合”里 ⇔ 该父项有子项
        using var database = new AllDatabase();
        await using var context = database.CreateContext();

        var parents = await context.Parents
            .Where(parent => context.Children.Select(child => child.ParentId).Contains(parent.Id))
            .OrderBy(parent => parent.Id)
            .ToListAsync();

        Assert.Equal(new[] { 1 }, parents.Select(p => p.Id));
    }

    [Fact]
    public async Task 重写器_把Contains_over_queryable改成Subqueryable()
    {
        using var database = new AllDatabase();
        await using var context = database.CreateContext();

        Expression<Func<AllParent, bool>> predicate =
            parent => context.Children.Select(child => child.ParentId).Contains(parent.Id);

        var rewritten = SqlSugarSubqueryRewriter.Rewrite(predicate, context);
        var text = rewritten.ToString();

        Assert.NotSame(predicate, rewritten);
        Assert.Contains("Subqueryable", text);
        Assert.DoesNotContain(".Contains(", text);
    }

    [Fact]
    public async Task 重写器_把All改成Not_Subqueryable()
    {
        using var database = new AllDatabase();
        await using var context = database.CreateContext();

        Expression<Func<AllParent, bool>> predicate =
            parent => context.Children.All(child => child.ParentId != parent.Id);

        var rewritten = SqlSugarSubqueryRewriter.Rewrite(predicate, context);
        var text = rewritten.ToString();

        Assert.NotSame(predicate, rewritten);
        Assert.Contains("Subqueryable", text);
        Assert.Contains("Not(", text);
        Assert.DoesNotContain(".All(", text);
    }

    private sealed class AllDatabase : IDisposable
    {
        private readonly string _databasePath =
            Path.Combine(Path.GetTempPath(), $"wta-sugar-all-{Guid.NewGuid():N}.db");

        public AllDatabase()
        {
            SqliteConnection.ClearAllPools();
            var options = CreateOptions();

            using (var context = new AllDbContext(options))
            {
                context.Database.EnsureCreated();
            }

            // 用裸 SQL 播种：避免普通 SqlSugar 客户端抢先建立实体元数据（表名映射会失配）
            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={_databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true
            });
            client.Ado.ExecuteCommand("INSERT INTO all_parents (Id, Name) VALUES (1, 'p1')");
            client.Ado.ExecuteCommand("INSERT INTO all_parents (Id, Name) VALUES (2, 'p2')");
            client.Ado.ExecuteCommand("INSERT INTO all_children (Id, ParentId) VALUES (1, 1)");
            client.Ado.ExecuteCommand("INSERT INTO all_children (Id, ParentId) VALUES (2, 1)");
        }

        public AllDbContext CreateContext() => new(CreateOptions());

        private DbContextOptions<AllDbContext> CreateOptions()
            => new DbContextOptionsBuilder<AllDbContext>()
                .UseSqlSugar($"Data Source={_databasePath}")
                .Options;

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(_databasePath); } catch { }
        }
    }
}

[System.ComponentModel.DataAnnotations.Schema.Table("all_parents")]
public class AllParent
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

[System.ComponentModel.DataAnnotations.Schema.Table("all_children")]
public class AllChild
{
    public int Id { get; set; }

    public int ParentId { get; set; }
}

public class AllDbContext(DbContextOptions<AllDbContext> options) : DbContext(options)
{
    public DbSet<AllParent> Parents => Set<AllParent>();

    public DbSet<AllChild> Children => Set<AllChild>();
}
