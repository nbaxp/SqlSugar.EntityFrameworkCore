using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 闸门回归（续）：下推前会检查若干“不支持就回退”的条件，这里锁住其中
/// <b>最可能造成错误结果</b>的：
/// 1) **可选外键**的引用导航——下推只用 INNER JOIN，若未拦住会把无导航的行<b>丢行</b>；
/// 2) **内层实体带全局过滤器**的集合导航——若未拦住会把被过滤掉的行<b>当成命中</b>；
/// 3) **非当前元素别名（根别名）上的导航**——若未拦住会把关联绑到错误的别名上。
/// 都必须回退客户端求值并给出正确结果。
/// </summary>
public class SqlSugarPushdownGateFallbackTests
{
    [Fact]
    public async Task 可选外键的引用导航_不回退则丢行_必须回退且结果完整()
    {
        using var database = new GateDatabase();
        await using var context = database.CreateGateContext();

        // Children: c1(owner=o1) / c2(null) / c3(null, 非活动) / c4(p2, null)
        // 正确结果应含 4 行（其中 3 行为 null）；若被误下推为 INNER JOIN，null 的行会消失。
        var owners = await context.Parents
            .SelectMany(parent => parent.Children)
            .Select(child => child.Owner != null ? child.Owner.Name : null)
            .ToListAsync();

        Assert.Equal(4, owners.Count);
        Assert.Contains("o1", owners);
        Assert.Equal(3, owners.Count(name => name is null));
    }

    [Fact]
    public async Task 内层实体带全局过滤器_集合导航Any_回退后过滤器仍生效()
    {
        using var database = new GateDatabase();
        await using var context = database.CreateFilteredGateContext();

        // gate_children 上有全局过滤器 IsActive；c3 被过滤掉 → 不应命中
        var active = await context.Parents
            .Where(parent => parent.Children.Any(child => child.Name == "c3"))
            .ToListAsync();
        Assert.Empty(active);

        // c1 未被过滤 → 应命中
        var hit = await context.Parents
            .Where(parent => parent.Children.Any(child => child.Name == "c1"))
            .ToListAsync();
        Assert.Equal([1], hit.Select(parent => parent.Id));
    }

    [Fact]
    public async Task 根别名上的导航_在展开链之前_回退后结果正确()
    {
        using var database = new GateDatabase();
        await using var context = database.CreateGateContext();

        // 导航挂在**根**别名（parent.Owner）上，而链里已有展开（Join）——不属于“当前元素别名”上的导航，
        // 必须回退；绑错别名会得出错误结果（这里 p2 有子项 c4，不下推/绑错都会暴露）。
        var names = await context.Parents
            .Where(parent => parent.Owner != null)
            .SelectMany(parent => parent.Children)
            .Select(child => child.Name)
            .OrderBy(name => name)
            .ToListAsync();

        Assert.Equal(["c1", "c2", "c3"], names);
    }

    private sealed class GateDatabase : IDisposable
    {
        private readonly string _databasePath =
            Path.Combine(Path.GetTempPath(), $"wta-sugar-gate-{Guid.NewGuid():N}.db");

        public GateDatabase()
        {
            SqliteConnection.ClearAllPools();
            var options = new DbContextOptionsBuilder<GateDbContext>()
                .UseSqlSugar($"Data Source={_databasePath}")
                .Options;

            using (var context = new GateDbContext(options))
            {
                context.Database.EnsureCreated();
            }

            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={_databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true
            });
            client.Ado.ExecuteCommand("INSERT INTO gate_owners (Id, Name) VALUES (1, 'o1')");
            client.Ado.ExecuteCommand("INSERT INTO gate_owners (Id, Name) VALUES (2, 'o2')");
            client.Ado.ExecuteCommand("INSERT INTO gate_parents (Id, Name, OwnerId) VALUES (1, 'p1', 1)");
            client.Ado.ExecuteCommand("INSERT INTO gate_parents (Id, Name, OwnerId) VALUES (2, 'p2', NULL)");
            client.Ado.ExecuteCommand("INSERT INTO gate_children (Id, ParentId, OwnerId, ReviewerId, Name, IsActive) VALUES (1, 1, 1, 2, 'c1', 1)");
            client.Ado.ExecuteCommand("INSERT INTO gate_children (Id, ParentId, OwnerId, ReviewerId, Name, IsActive) VALUES (2, 1, NULL, NULL, 'c2', 1)");
            client.Ado.ExecuteCommand("INSERT INTO gate_children (Id, ParentId, OwnerId, ReviewerId, Name, IsActive) VALUES (3, 1, NULL, NULL, 'c3', 0)");
            client.Ado.ExecuteCommand("INSERT INTO gate_children (Id, ParentId, OwnerId, ReviewerId, Name, IsActive) VALUES (4, 2, NULL, NULL, 'c4', 1)");
        }

        public GateDbContext CreateGateContext()
            => new(new DbContextOptionsBuilder<GateDbContext>()
                .UseSqlSugar($"Data Source={_databasePath}")
                .Options);

        public FilteredGateDbContext CreateFilteredGateContext()
            => new(new DbContextOptionsBuilder<FilteredGateDbContext>()
                .UseSqlSugar($"Data Source={_databasePath}")
                .Options);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(_databasePath); } catch { }
        }
    }
}

[System.ComponentModel.DataAnnotations.Schema.Table("gate_parents")]
public class GateParent
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>可选外键（nullable）。</summary>
    public int? OwnerId { get; set; }

    public GateOwner? Owner { get; set; }

    public List<GateChild> Children { get; set; } = [];
}

[System.ComponentModel.DataAnnotations.Schema.Table("gate_children")]
public class GateChild
{
    public int Id { get; set; }

    public int ParentId { get; set; }

    /// <summary>可选外键（nullable）。</summary>
    public int? OwnerId { get; set; }

    /// <summary>指向同一目标表的第二个可选引用导航（用于“一个比较里含多个导航”的闸门）。</summary>
    public int? ReviewerId { get; set; }

    public string Name { get; set; } = string.Empty;

    public bool IsActive { get; set; }

    public GateOwner? Owner { get; set; }

    public GateOwner? Reviewer { get; set; }
}

[System.ComponentModel.DataAnnotations.Schema.Table("gate_owners")]
public class GateOwner
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

/// <summary>无全局过滤器。</summary>
public class GateDbContext(DbContextOptions<GateDbContext> options) : DbContext(options)
{
    public DbSet<GateParent> Parents => Set<GateParent>();

    public DbSet<GateChild> Children => Set<GateChild>();

    public DbSet<GateOwner> Owners => Set<GateOwner>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => GateModel.Configure(modelBuilder);
}

/// <summary>在 GateChild 上带全局过滤器（IsActive）——用于验证子查询下推不会绕过过滤器。</summary>
public class FilteredGateDbContext(DbContextOptions<FilteredGateDbContext> options) : DbContext(options)
{
    public DbSet<GateParent> Parents => Set<GateParent>();

    public DbSet<GateChild> Children => Set<GateChild>();

    public DbSet<GateOwner> Owners => Set<GateOwner>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        GateModel.Configure(modelBuilder);
        modelBuilder.Entity<GateChild>().HasQueryFilter(child => child.IsActive);
    }
}

internal static class GateModel
{
    /// <summary>显式配置外键（否则 EF 按约定生成影子外键，Provider 不支持影子键）。</summary>
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GateParent>()
            .HasMany(parent => parent.Children)
            .WithOne()
            .HasForeignKey(child => child.ParentId);

        modelBuilder.Entity<GateParent>()
            .HasOne(parent => parent.Owner)
            .WithMany()
            .HasForeignKey(parent => parent.OwnerId)
            .IsRequired(false);

        // 可选引用导航：OwnerId 为 nullable → 外键非必需
        modelBuilder.Entity<GateChild>()
            .HasOne(child => child.Owner)
            .WithMany()
            .HasForeignKey(child => child.OwnerId)
            .IsRequired(false);

        // 第二个指向同一目标表的引用导航（可选）
        modelBuilder.Entity<GateChild>()
            .HasOne(child => child.Reviewer)
            .WithMany()
            .HasForeignKey(child => child.ReviewerId)
            .IsRequired(false);
    }
}
