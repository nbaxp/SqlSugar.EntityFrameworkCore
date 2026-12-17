using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 树实体继承体系（镜像 backend 的 <c>BaseTreeEntity&lt;TEntity&gt;</c> → <c>TEntity</c>）。
/// </summary>
[Table("ctree_items")]
public abstract class CastTreeBase<TEntity>
    where TEntity : CastTreeBase<TEntity>
{
    public Guid Id { get; set; }

    public string Number { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public Guid? ParentId { get; set; }
}

public class CastTreeItem : CastTreeBase<CastTreeItem>
{
    public string Name { get; set; } = string.Empty;
}

public class CastTreeDbContext(DbContextOptions<CastTreeDbContext> options) : DbContext(options)
{
    public DbSet<CastTreeItem> Items => Set<CastTreeItem>();
}

/// <summary>
/// 契约形状（backend GenericAppService 真实用法）：
/// <c>Repository.Query().Cast&lt;BaseTreeEntity&lt;TEntity&gt;&gt;().Where(o =&gt; o.Path.StartsWith(prefix))</c>。
/// Cast 到基类属向上转型、按 EF 语义是冗余的（SQL 侧无操作），
/// 但**后续步骤的 lambda 参数类型是基类**，而 SQL 元素类型是派生类型——这一组合必须可用。
/// </summary>
public class SqlSugarCastToBaseTests
{
    [Fact]
    public async Task Cast到基类_可继续Where与FirstOrDefault()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new CastTreeDbContext(options);

            var children = await context.Items
                .AsNoTracking()
                .Cast<CastTreeBase<CastTreeItem>>()
                .Where(item => item.Path.StartsWith("0001"))
                .ToListAsync();

            Assert.Equal(3, children.Count);
            Assert.All(children, item => Assert.StartsWith("0001", item.Path));

            var first = await context.Items
                .Cast<CastTreeBase<CastTreeItem>>()
                .FirstOrDefaultAsync(item => item.Number == "00010001");
            Assert.NotNull(first);
            Assert.Equal("0001/00010001", first!.Path);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// backend <c>GenericAppService.PrepareQuery</c> 的真实链：
    /// 上转（<c>Cast&lt;BaseTreeEntity&lt;TEntity&gt;&gt;</c>）→ 用基类属性过滤 → **再下转回 TEntity**。
    /// 下转目标就是查询根实体类型，SQL 侧本就无需操作（对齐 EF：目标为根/基类时 Cast 冗余）。
    /// </summary>
    [Fact]
    public async Task 上转过滤后下转回实体类型_可用()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new CastTreeDbContext(options);

            var treeQuery = context.Items.AsNoTracking().Cast<CastTreeBase<CastTreeItem>>();
            treeQuery = treeQuery.Where(item => item.ParentId == null);
            var query = treeQuery.Cast<CastTreeItem>();

            Assert.Equal(1, query.Count());

            var rows = await query.ToListAsync();
            var row = Assert.Single(rows);
            Assert.Equal("0001", row.Number);
            Assert.IsType<CastTreeItem>(row);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// 组合矩阵用例（因为“逐个报错形状补测试”会漏相邻组合）：cast 之后**再跟各种后续算子**。
    /// 特别是 <c>Cast → Select(标量)</c>——backend <c>GenericAppService.BuildQuery</c> 里
    /// <c>query.Select(e =&gt; e.Id).ToList()</c> 正是这个组合（曾报 ArgumentException：用 List&lt;实体&gt; 装 Guid）。
    /// </summary>
    [Fact]
    public async Task Cast之后的后续算子组合_投影标量_计数_Any_排序分页()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new CastTreeDbContext(options);

            var treeQuery = context.Items.AsNoTracking().Cast<CastTreeBase<CastTreeItem>>();

            // cast → Select(标量) → ToList
            var ids = treeQuery.Where(item => item.ParentId == null).Select(item => item.Id).ToList();
            Assert.Single(ids);
            Assert.IsType<Guid>(ids[0]);

            // cast → Count / Any
            Assert.Equal(1, treeQuery.Count(item => item.ParentId == null));
            Assert.True(treeQuery.Any());

            // cast → OrderBy → Skip/Take → Select(标量)
            var paged = treeQuery
                .OrderBy(item => item.Number)
                .Skip(1)
                .Take(1)
                .Select(item => item.Number)
                .ToList();
            Assert.Equal(["00010001"], paged);

            // cast → 下转回实体 → Select(标量)（backend 的真实链尾）
            var backAndProject = treeQuery.Cast<CastTreeItem>().Select(item => item.Name).ToList();
            Assert.Equal(3, backAndProject.Count);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<CastTreeDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-castbase-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<CastTreeDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new CastTreeDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand(
            "INSERT INTO ctree_items (Id, Number, Path, ParentId, Name) VALUES ('11111111-1111-1111-1111-111111111111', '0001', '0001', NULL, 'root')");
        client.Ado.ExecuteCommand(
            "INSERT INTO ctree_items (Id, Number, Path, ParentId, Name) VALUES ('22222222-2222-2222-2222-222222222222', '00010001', '0001/00010001', '11111111-1111-1111-1111-111111111111', 'child')");
        client.Ado.ExecuteCommand(
            "INSERT INTO ctree_items (Id, Number, Path, ParentId, Name) VALUES ('33333333-3333-3333-3333-333333333333', '00010002', '0001/00010002', '11111111-1111-1111-1111-111111111111', 'child2')");

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
