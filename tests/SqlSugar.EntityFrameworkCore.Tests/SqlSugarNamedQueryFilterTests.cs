using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>具名过滤器测试实体（对应 backend 的软删 + 租户两个具名过滤器）。</summary>
[System.ComponentModel.DataAnnotations.Schema.Table("named_filtered_users")]
public class NamedFilteredUser
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }

    public int TenantId { get; set; }
}

/// <summary>匿名过滤器实体（未命名过滤器不应被具名忽略关闭）。</summary>
[System.ComponentModel.DataAnnotations.Schema.Table("anon_filtered_users")]
public class AnonymousFilteredUser
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }
}

public class NamedFilterDbContext(DbContextOptions<NamedFilterDbContext> options) : DbContext(options)
{
    public int CurrentTenantId { get; set; } = 1;

    public DbSet<NamedFilteredUser> Users => Set<NamedFilteredUser>();

    public DbSet<AnonymousFilteredUser> AnonymousUsers => Set<AnonymousFilteredUser>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // 与 backend BaseDbContext 同形：两个具名过滤器
        modelBuilder.Entity<NamedFilteredUser>()
            .HasQueryFilter(nameof(NamedFilteredUser.IsDeleted), user => !user.IsDeleted)
            .HasQueryFilter(nameof(NamedFilteredUser.TenantId), user => user.TenantId == CurrentTenantId);

        modelBuilder.Entity<AnonymousFilteredUser>()
            .HasQueryFilter(user => !user.IsDeleted);
    }
}

/// <summary>
/// 具名全局查询过滤器的选择性忽略（<c>IgnoreQueryFilters(names)</c>）：
/// 只关闭同名的具名过滤器，匿名过滤器与其它具名过滤器保持生效（对齐 EF 语义）。
/// </summary>
public class SqlSugarNamedQueryFilterTests
{
    [Fact]
    public async Task 默认应用全部过滤器()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NamedFilterDbContext(options);

            var users = await context.Users.OrderBy(x => x.Id).ToListAsync();

            Assert.Equal([1], users.Select(x => x.Id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 具名忽略软删_租户过滤器仍生效()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NamedFilterDbContext(options);

            var users = await context.Users
                .IgnoreQueryFilters([nameof(NamedFilteredUser.IsDeleted)])
                .OrderBy(x => x.Id)
                .ToListAsync();

            // 可见租户 1 的软删行，但不得越租户
            Assert.Equal([1, 2], users.Select(x => x.Id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 具名忽略租户_软删过滤器仍生效()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NamedFilterDbContext(options);

            var users = await context.Users
                .IgnoreQueryFilters([nameof(NamedFilteredUser.TenantId)])
                .OrderBy(x => x.Id)
                .ToListAsync();

            Assert.Equal([1, 3], users.Select(x => x.Id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 无参忽略_关闭全部过滤器()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NamedFilterDbContext(options);

            var users = await context.Users.IgnoreQueryFilters().OrderBy(x => x.Id).ToListAsync();

            Assert.Equal([1, 2, 3, 4], users.Select(x => x.Id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 匿名过滤器不被具名忽略关闭()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NamedFilterDbContext(options);

            var withNamedIgnore = await context.AnonymousUsers
                .IgnoreQueryFilters([nameof(NamedFilteredUser.IsDeleted)])
                .OrderBy(x => x.Id)
                .ToListAsync();
            Assert.Equal([1], withNamedIgnore.Select(x => x.Id));

            var withFullIgnore = await context.AnonymousUsers
                .IgnoreQueryFilters()
                .OrderBy(x => x.Id)
                .ToListAsync();
            Assert.Equal([1, 2], withFullIgnore.Select(x => x.Id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 具名忽略与匿名过滤器共存时各自独立()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NamedFilterDbContext(options);

            // 两个具名过滤器同时忽略 → 只剩匿名过滤器（此处实体无匿名过滤器，即全部可见）
            var users = await context.Users
                .IgnoreQueryFilters([nameof(NamedFilteredUser.IsDeleted), nameof(NamedFilteredUser.TenantId)])
                .OrderBy(x => x.Id)
                .ToListAsync();

            Assert.Equal([1, 2, 3, 4], users.Select(x => x.Id));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task ExecuteUpdate与ExecuteDelete_遵循具名过滤与租户过滤()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NamedFilterDbContext(options);

            // 1) 默认：软删 + 租户都生效 → 只能改到租户 1 且未软删的行（Id=1）
            var updated = await context.Users.ExecuteUpdateAsync(setters => setters.SetProperty(user => user.Name, "X"));
            Assert.Equal(1, updated);

            // 2) 具名忽略软删：可改到租户 1 的软删行（Id=2），但**不得越租户**（Id=3/4 不动）
            var userIds = await context.Users
                .IgnoreQueryFilters([nameof(NamedFilteredUser.IsDeleted)])
                .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.Name, "Y"));
            Assert.Equal(2, userIds);

            var renamed = await context.Users
                .IgnoreQueryFilters([nameof(NamedFilteredUser.IsDeleted)])
                .OrderBy(user => user.Id)
                .Select(user => user.Name)
                .ToListAsync();
            Assert.Equal(["Y", "Y"], renamed);

            // 3) 删除同样受过滤器约束（只剩租户 1 未软删的那一行）
            var deleted = await context.Users.ExecuteDeleteAsync();
            Assert.Equal(1, deleted);

            // 剩余（带全部过滤器看）：租户 1 的软删行 + 租户 2 的两行
            Assert.Equal(3, await context.Users.IgnoreQueryFilters().CountAsync());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<NamedFilterDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-namedfilter-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<NamedFilterDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new NamedFilterDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO named_filtered_users (Id, Name, IsDeleted, TenantId) VALUES (1, 'A1', 0, 1)");
        client.Ado.ExecuteCommand("INSERT INTO named_filtered_users (Id, Name, IsDeleted, TenantId) VALUES (2, 'A2', 1, 1)");
        client.Ado.ExecuteCommand("INSERT INTO named_filtered_users (Id, Name, IsDeleted, TenantId) VALUES (3, 'B1', 0, 2)");
        client.Ado.ExecuteCommand("INSERT INTO named_filtered_users (Id, Name, IsDeleted, TenantId) VALUES (4, 'B2', 1, 2)");
        client.Ado.ExecuteCommand("INSERT INTO anon_filtered_users (Id, Name, IsDeleted) VALUES (1, 'X', 0)");
        client.Ado.ExecuteCommand("INSERT INTO anon_filtered_users (Id, Name, IsDeleted) VALUES (2, 'Y', 1)");

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
