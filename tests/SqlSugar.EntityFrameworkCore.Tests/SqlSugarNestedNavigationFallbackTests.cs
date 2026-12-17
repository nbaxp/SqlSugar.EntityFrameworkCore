using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 闸门回归：本会话新增的下推（引用导航→JOIN、集合导航 Any→EXISTS、内层引用导航→嵌套 EXISTS）
/// 都带“不支持就回退客户端求值”的闸门。<b>回退路径必须仍然给出正确结果</b>——
/// 这里锁住 backend 最深形状：<c>Any</c> 的内层再套**集合导航**（AuthAppService 的
/// <c>o.UserRoles.Any(x =&gt; x.Role.RolePermissions.Any(...))</c> 同形），当前应回退（隐式 Include）且结果正确。
/// </summary>
/// <remarks>
/// 这两个用例曾抓出真 bug：集合导航重写器原本“先下探子节点再重写”，导致内层集合导航先被重写成
/// Subqueryable、外层“内层再套子查询→回退”的闸门失效，产出双重嵌套 EXISTS；SqlSugar 对双层嵌套
/// 子查询无法正确限定别名（生成 <c>(ItemId = Id)</c> 这类未限定条件），结果错误。现改为“先判定再下探”。
/// </remarks>
public class SqlSugarNestedNavigationFallbackTests
{
    [Fact]
    public async Task 集合导航Any_内层再套集合导航_回退后结果正确()
    {
        using var database = new GuardDatabase();
        await using var context = database.CreateContext();

        var parents = await context.Parents
            .Where(parent => parent.Items.Any(item => item.SubItems.Any(sub => sub.Id == 1)))
            .OrderBy(parent => parent.Id)
            .Select(parent => parent.Id)
            .ToListAsync();

        Assert.Equal([1], parents);
    }

    [Fact]
    public async Task 集合导航Any_内层再套集合导航_取回实体也正确()
    {
        using var database = new GuardDatabase();
        await using var context = database.CreateContext();

        // 无匹配子子项 → 空结果；同时验证回退时实体图（Items/SubItems）被正确加载
        var parents = await context.Parents
            .Where(parent => parent.Items.Any(item => item.SubItems.Any(sub => sub.Id == 99)))
            .ToListAsync();

        Assert.Empty(parents);

        var all = await context.Parents.OrderBy(parent => parent.Id).ToListAsync();
        Assert.Equal([1, 2], all.Select(parent => parent.Id));
        Assert.Equal([1], all[0].Items.Select(item => item.Id));
        Assert.Equal([1], all[0].Items[0].SubItems.Select(sub => sub.Id));
        Assert.Empty(all[1].Items[0].SubItems);
    }

    private sealed class GuardDatabase : IDisposable
    {
        private readonly string _databasePath =
            Path.Combine(Path.GetTempPath(), $"wta-sugar-guard-{Guid.NewGuid():N}.db");

        public GuardDatabase()
        {
            SqliteConnection.ClearAllPools();
            var options = CreateOptions();

            using (var context = new GuardDbContext(options))
            {
                context.Database.EnsureCreated();
            }

            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={_databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true
            });
            client.Ado.ExecuteCommand("INSERT INTO guard_parents (Id) VALUES (1)");
            client.Ado.ExecuteCommand("INSERT INTO guard_parents (Id) VALUES (2)");
            client.Ado.ExecuteCommand("INSERT INTO guard_items (Id, ParentId) VALUES (1, 1)");
            client.Ado.ExecuteCommand("INSERT INTO guard_items (Id, ParentId) VALUES (2, 2)");
            client.Ado.ExecuteCommand("INSERT INTO guard_sub_items (Id, ItemId) VALUES (1, 1)");
        }

        public GuardDbContext CreateContext() => new(CreateOptions());

        private DbContextOptions<GuardDbContext> CreateOptions()
            => new DbContextOptionsBuilder<GuardDbContext>()
                .UseSqlSugar($"Data Source={_databasePath}")
                .Options;

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(_databasePath); } catch { }
        }
    }
}

[System.ComponentModel.DataAnnotations.Schema.Table("guard_parents")]
public class GuardParent
{
    public int Id { get; set; }

    public List<GuardItem> Items { get; set; } = [];
}

[System.ComponentModel.DataAnnotations.Schema.Table("guard_items")]
public class GuardItem
{
    public int Id { get; set; }

    public int ParentId { get; set; }

    public List<GuardSubItem> SubItems { get; set; } = [];
}

[System.ComponentModel.DataAnnotations.Schema.Table("guard_sub_items")]
public class GuardSubItem
{
    public int Id { get; set; }

    public int ItemId { get; set; }
}

public class GuardDbContext(DbContextOptions<GuardDbContext> options) : DbContext(options)
{
    public DbSet<GuardParent> Parents => Set<GuardParent>();

    public DbSet<GuardItem> Items => Set<GuardItem>();

    public DbSet<GuardSubItem> SubItems => Set<GuardSubItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // 显式配置外键：否则 EF 会按约定生成影子外键（Provider 不支持影子键）。
        modelBuilder.Entity<GuardParent>()
            .HasMany(parent => parent.Items)
            .WithOne()
            .HasForeignKey(item => item.ParentId);

        modelBuilder.Entity<GuardItem>()
            .HasMany(item => item.SubItems)
            .WithOne()
            .HasForeignKey(subItem => subItem.ItemId);
    }
}
