using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 多跳集合选择器下推：<c>SelectMany(ur =&gt; ur.Role!.RolePermissions.Where(...))</c>
/// —— 中间过**必需外键的引用导航**，末尾是集合导航。形状对应 backend 权限链
/// （<c>MenuInfoAppService</c> / <c>PermissionAppService</c> / <c>RoleAppService</c>）。
/// </summary>
public class SqlSugarMultiHopSelectManyTests
{
    [Fact]
    public async Task 多跳集合选择器_下推为多级INNER_JOIN()
    {
        using var database = new MultiHopDatabase();
        await using var context = database.CreateContext();

        var ids = await context.UserRoles
            .Where(userRole => userRole.UserId == 1)
            .SelectMany(userRole => userRole.Role!.RolePermissions.Where(rolePermission => !rolePermission.Disabled))
            .Select(rolePermission => rolePermission.Id)
            .ToListAsync();

        Assert.Equal([1], ids);

        // 下推成立：源实体（UserRole/Role/RolePermission）都不会被物化
        Assert.Empty(context.ChangeTracker.Entries<SmUserRole>());
        Assert.Empty(context.ChangeTracker.Entries<SmRole>());
        Assert.Empty(context.ChangeTracker.Entries<SmRolePermission>());
    }

    [Fact]
    public async Task 多跳集合选择器_取回实体()
    {
        using var database = new MultiHopDatabase();
        await using var context = database.CreateContext();

        var rows = await context.UserRoles
            .SelectMany(userRole => userRole.Role!.RolePermissions)
            .OrderBy(rolePermission => rolePermission.Id)
            .ToListAsync();

        Assert.Equal([1, 2], rows.Select(row => row.Id));
    }

    [Fact]
    public async Task 集合选择器内再投影_下推为JOIN加投影()
    {
        using var database = new MultiHopDatabase();
        await using var context = database.CreateContext();

        // 形状与 backend StoreHomepageAppService:109 同形：内层字段 + 外层参数混合投影
        var rows = await context.UserRoles
            .Where(userRole => userRole.UserId == 1)
            .SelectMany(userRole => userRole.Role!.RolePermissions
                .Where(rolePermission => !rolePermission.Disabled)
                .Select(rolePermission => new { rolePermission.Id, UserRoleId = userRole.Id }))
            .ToListAsync();

        var row = Assert.Single(rows);
        Assert.Equal(1, row.Id);
        Assert.Equal(1, row.UserRoleId);

        // 下推成立：源实体未被物化
        Assert.Empty(context.ChangeTracker.Entries<SmUserRole>());
        Assert.Empty(context.ChangeTracker.Entries<SmRolePermission>());
    }

    private sealed class MultiHopDatabase : IDisposable
    {
        private readonly string _databasePath =
            Path.Combine(Path.GetTempPath(), $"wta-sugar-multihop-{Guid.NewGuid():N}.db");

        public MultiHopDatabase()
        {
            SqliteConnection.ClearAllPools();
            var options = new DbContextOptionsBuilder<MultiHopDbContext>()
                .UseSqlSugar($"Data Source={_databasePath}")
                .Options;

            using (var context = new MultiHopDbContext(options))
            {
                context.Database.EnsureCreated();
            }

            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={_databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true
            });
            client.Ado.ExecuteCommand("INSERT INTO sm_users (Id, Name) VALUES (1, 'u1')");
            client.Ado.ExecuteCommand("INSERT INTO sm_roles (Id, Number) VALUES (1, 'admin')");
            client.Ado.ExecuteCommand("INSERT INTO sm_permissions (Id, Number) VALUES (1, 'P1')");
            client.Ado.ExecuteCommand("INSERT INTO sm_permissions (Id, Number) VALUES (2, 'P2')");
            client.Ado.ExecuteCommand("INSERT INTO sm_user_roles (Id, UserId, RoleId) VALUES (1, 1, 1)");
            client.Ado.ExecuteCommand("INSERT INTO sm_role_permissions (Id, RoleId, PermissionId, Disabled) VALUES (1, 1, 1, 0)");
            client.Ado.ExecuteCommand("INSERT INTO sm_role_permissions (Id, RoleId, PermissionId, Disabled) VALUES (2, 1, 2, 1)");
        }

        public MultiHopDbContext CreateContext()
            => new(new DbContextOptionsBuilder<MultiHopDbContext>()
                .UseSqlSugar($"Data Source={_databasePath}")
                .Options);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(_databasePath); } catch { }
        }
    }
}

[System.ComponentModel.DataAnnotations.Schema.Table("sm_users")]
public class SmUser
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

[System.ComponentModel.DataAnnotations.Schema.Table("sm_roles")]
public class SmRole
{
    public int Id { get; set; }

    public string Number { get; set; } = string.Empty;

    public List<SmRolePermission> RolePermissions { get; set; } = [];
}

[System.ComponentModel.DataAnnotations.Schema.Table("sm_permissions")]
public class SmPermission
{
    public int Id { get; set; }

    public string Number { get; set; } = string.Empty;
}

[System.ComponentModel.DataAnnotations.Schema.Table("sm_user_roles")]
public class SmUserRole
{
    public int Id { get; set; }

    public int UserId { get; set; }

    public int RoleId { get; set; }

    public SmRole? Role { get; set; }
}

[System.ComponentModel.DataAnnotations.Schema.Table("sm_role_permissions")]
public class SmRolePermission
{
    public int Id { get; set; }

    public int RoleId { get; set; }

    public int PermissionId { get; set; }

    public bool Disabled { get; set; }

    public SmPermission? Permission { get; set; }
}

public class MultiHopDbContext(DbContextOptions<MultiHopDbContext> options) : DbContext(options)
{
    public DbSet<SmUser> Users => Set<SmUser>();

    public DbSet<SmUserRole> UserRoles => Set<SmUserRole>();

    public DbSet<SmRole> Roles => Set<SmRole>();

    public DbSet<SmRolePermission> RolePermissions => Set<SmRolePermission>();

    public DbSet<SmPermission> Permissions => Set<SmPermission>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // 显式配置外键（否则 EF 按约定生成影子外键，Provider 不支持影子键）
        modelBuilder.Entity<SmUserRole>()
            .HasOne(userRole => userRole.Role)
            .WithMany()
            .HasForeignKey(userRole => userRole.RoleId);

        modelBuilder.Entity<SmRole>()
            .HasMany(role => role.RolePermissions)
            .WithOne()
            .HasForeignKey(rolePermission => rolePermission.RoleId);

        modelBuilder.Entity<SmRolePermission>()
            .HasOne(rolePermission => rolePermission.Permission)
            .WithMany()
            .HasForeignKey(rolePermission => rolePermission.PermissionId);
    }
}
