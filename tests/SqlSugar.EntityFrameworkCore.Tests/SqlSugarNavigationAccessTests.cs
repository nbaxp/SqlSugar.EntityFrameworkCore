using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>导航访问在查询内使用的回归模型（对应 backend 的 User → UserRole → Role）。</summary>
[Table("navi_users")]
public class NaviUser
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public ICollection<NaviUserRole> UserRoles { get; set; } = [];
}

[Table("navi_user_roles")]
public class NaviUserRole
{
    public int Id { get; set; }

    public int UserId { get; set; }

    public int RoleId { get; set; }

    public NaviRole? Role { get; set; }
}

[Table("navi_roles")]
public class NaviRole
{
    public int Id { get; set; }

    public string Number { get; set; } = string.Empty;
}

public class NaviDbContext(DbContextOptions<NaviDbContext> options) : DbContext(options)
{
    public DbSet<NaviUser> Users => Set<NaviUser>();

    public DbSet<NaviUserRole> UserRoles => Set<NaviUserRole>();

    public DbSet<NaviRole> Roles => Set<NaviRole>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NaviUser>()
            .HasMany(user => user.UserRoles)
            .WithOne()
            .HasForeignKey(userRole => userRole.UserId);

        modelBuilder.Entity<NaviUserRole>()
            .HasOne(userRole => userRole.Role)
            .WithMany()
            .HasForeignKey(userRole => userRole.RoleId);
    }
}

/// <summary>
/// 查询步骤里引用导航属性（如 <c>SelectMany(u =&gt; u.UserRoles).Select(ur =&gt; ur.Role.Number)</c>）：
/// SqlSugar 无法把导航翻成列（实测报 “当前表达式 t1.Role.Number 不支持”），
/// 现整条链回退客户端求值，结果与 EF 一致。
/// </summary>
public class SqlSugarNavigationAccessTests
{
    [Fact]
    public async Task 展开集合后访问引用导航()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var numbers = await context.Users
                .Where(user => user.Name == "u1")
                .SelectMany(user => user.UserRoles)
                .Select(userRole => userRole.Role!.Number)
                .Distinct()
                .ToListAsync();

            Assert.Equal(["admin", "viewer"], numbers.OrderBy(number => number));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 根谓词里访问导航()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var users = await context.Users
                .Where(user => user.UserRoles.Any(userRole => userRole.Role!.Number == "admin"))
                .OrderBy(user => user.Id)
                .ToListAsync();

            var user = Assert.Single(users);
            Assert.Equal("u1", user.Name);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// 回归：**终止运算符的谓词**里访问导航（backend AuthAppService.HasPermission 的真实形状）。
    /// 这类谓词在执行期才转成 Where 步骤，因此必须纳入“导航访问”检测，否则会直推给 SqlSugar 报
    /// “当前表达式 rp.Permission.Number 不支持”。
    /// </summary>
    [Fact]
    public async Task 终止谓词里访问导航_Any与Count()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var hasAdmin = await context.UserRoles
                .AnyAsync(userRole => userRole.Role!.Number == "admin");
            Assert.True(hasAdmin);

            var count = await context.UserRoles
                .CountAsync(userRole => userRole.Role!.Number == "viewer");
            Assert.Equal(2, count);

            var first = await context.UserRoles
                .FirstOrDefaultAsync(userRole => userRole.Role!.Number == "admin");
            Assert.NotNull(first);
            Assert.Equal(1, first!.UserId);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// 子查询谓词（<c>context.Set&lt;T&gt;().Any(e =&gt; ...)</c>）现已支持：重写为 SqlSugar 的
    /// <c>SqlFunc.Subqueryable&lt;T&gt;().Where(...).Any()</c>（EXISTS）。
    /// 关键：重写产物的 <c>.Where(...)</c> 参数必须是**裸 Lambda**（不能用 <c>Quote</c> 包装），
    /// 与编译器生成的官方写法一致；否则 <c>SubWhere.GetValue</c> 会 NRE。
    /// 种子：u1、u2 都持有角色 → 无角色用户为 0。
    /// </summary>
    [Fact]
    public async Task 子查询Any_已支持()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var withoutRoles = await context.Users
                .Where(user => !context.UserRoles.Any(role => role.UserId == user.Id))
                .ToListAsync();
            Assert.Empty(withoutRoles);

            var withRoles = await context.Users
                .Where(user => context.UserRoles.Any(role => role.UserId == user.Id))
                .ToListAsync();
            Assert.Equal(2, withRoles.Count);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// 矩阵组合：导航访问（含终结算子谓词）与**各种后续/终止算子**的组合，一次锁住相邻格子。
    /// </summary>
    [Fact]
    public async Task 导航访问_与各算子组合()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var withViewer = context.Users.Where(user => user.UserRoles.Any(role => role.Role!.Number == "viewer"));

            // 种子：u1→admin+viewer，u2→viewer，因此带 viewer 角色的用户是 2 个
            Assert.Equal(2, withViewer.Count());
            Assert.True(withViewer.Any());
            Assert.Equal(["u1", "u2"], withViewer.OrderBy(user => user.Id).Select(user => user.Name).ToList());
            Assert.Equal(2, withViewer.Distinct().Count());
            Assert.Equal("u1", withViewer.OrderBy(user => user.Id).First().Name);

            // 导航访问 + 排序 + 分页
            var paged = context.Users
                .Where(user => user.UserRoles.Any(role => role.Role!.Number == "viewer"))
                .OrderBy(user => user.Id)
                .Skip(0)
                .Take(1)
                .ToList();
            Assert.Single(paged);

            // SelectMany 展开后访问引用导航 + 去重（backend 权限链同形）
            var numbers = context.Users
                .Where(user => user.Name == "u1")
                .SelectMany(user => user.UserRoles)
                .Select(role => role.Role!.Number)
                .Distinct()
                .OrderBy(number => number)
                .ToList();
            Assert.Equal(["admin", "viewer"], numbers);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// 矩阵组合：跟踪标记 × 导航访问（客户端兜底路径）。
    /// 兜底路径是“先取行再内存求值”，变更跟踪必须与 EF 一致：默认跟踪、AsNoTracking 不跟踪。
    /// </summary>
    [Fact]
    public async Task 导航访问_与跟踪标记组合()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new NaviDbContext(options))
            {
                var rows = context.Users.Where(user => user.UserRoles.Any(role => role.Role!.Number == "viewer")).ToList();
                Assert.Equal(2, rows.Count);
                Assert.NotEmpty(context.ChangeTracker.Entries<NaviUser>());
            }

            await using (var context = new NaviDbContext(options))
            {
                var rows = context.Users.AsNoTracking()
                    .Where(user => user.UserRoles.Any(role => role.Role!.Number == "viewer"))
                    .ToList();

                Assert.Equal(2, rows.Count);
                Assert.Empty(context.ChangeTracker.Entries<NaviUser>());
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<NaviDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-navi-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new NaviDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO navi_roles (Id, Number) VALUES (1, 'admin')");
        client.Ado.ExecuteCommand("INSERT INTO navi_roles (Id, Number) VALUES (2, 'viewer')");
        client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (1, 'u1')");
        client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (2, 'u2')");
        client.Ado.ExecuteCommand("INSERT INTO navi_user_roles (Id, UserId, RoleId) VALUES (1, 1, 1)");
        client.Ado.ExecuteCommand("INSERT INTO navi_user_roles (Id, UserId, RoleId) VALUES (2, 1, 2)");
        client.Ado.ExecuteCommand("INSERT INTO navi_user_roles (Id, UserId, RoleId) VALUES (3, 2, 2)");

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
