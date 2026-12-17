using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// <c>Queryable.Join(inner, outerKey, innerKey, resultSelector)</c>（INNER JOIN）：
/// 支持的形状下推为 SQL <c>INNER JOIN</c>（结果选择器即投影）；
/// 其余形状（如投影之后再过滤/排序、多列键、嵌套 Join）回退客户端求值，结果与 EF 一致。
/// </summary>
public class SqlSugarInnerJoinTests
{
    [Fact]
    public async Task 内连接_结果正确且与EF一致()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var rows = await context.Users
                .AsNoTracking()
                .Join(
                    context.UserRoles.AsNoTracking(),
                    user => user.Id,
                    userRole => userRole.UserId,
                    (user, userRole) => new { user.Name, userRole.RoleId })
                .ToListAsync();

            // u1→role1、u1→role2、u2→role2（INNER JOIN 淘汰无匹配的左侧行）
            Assert.Equal(3, rows.Count);
            Assert.Equal(
                new[] { "u1:1", "u1:2", "u2:2" },
                rows.Select(row => $"{row.Name}:{row.RoleId}").OrderBy(text => text));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 内连接_结果选择器投影到实体侧()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 结果选择器只取内层实体的字段：别名仍应正确绑定。
            var roleIds = await context.Users
                .Join(
                    context.Roles,
                    user => user.Id,
                    role => role.Id,
                    (user, role) => new { role.Number })
                .ToListAsync();

            // 仅当 users.Id == roles.Id 时才有行：u1↔admin(1)、u2↔viewer(2)
            Assert.Equal(2, roleIds.Count);
            Assert.Contains(roleIds, row => row.Number == "admin");
            Assert.Contains(roleIds, row => row.Number == "viewer");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 内连接_投影之后再过滤_回退且结果正确()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // Join 之上还有 Where：结果选择器是匿名类型，不能绑定到实体别名 → 回退客户端求值。
            var count = await context.Users
                .Join(
                    context.UserRoles,
                    user => user.Id,
                    userRole => userRole.UserId,
                    (user, userRole) => new { user.Name, userRole.RoleId })
                .Where(row => row.RoleId == 2)
                .CountAsync();

            Assert.Equal(2, count);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 内连接_内侧带过滤_并入ON()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var rows = await context.Users
                .Join(
                    context.UserRoles.Where(userRole => userRole.RoleId == 2),
                    user => user.Id,
                    userRole => userRole.UserId,
                    (user, userRole) => new { user.Name })
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.Equal(new[] { "u1", "u2" }, rows.Select(row => row.Name).OrderBy(name => name));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<NaviDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-innerjoin-{Guid.NewGuid():N}.db");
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
