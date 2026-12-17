using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 只有带参构造的投影目标（record / DTO）——对齐 backend 的 <c>TenantInfo(Guid Id, string Number)</c>。
/// 回归背景：SqlSugar 的物化器只会 <c>newobj</c> 无参构造，投影到这类类型会在
/// <c>IDataReaderEntityBuilder.CreateBuilder</c> 抛 <c>ArgumentNullException(Parameter 'con')</c>；
/// 现改为回退客户端求值。
/// </summary>
public record ProjectedUser(int Id, string Name);

[Table("proj_users")]
public class ProjectionUser
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string Secret { get; set; } = string.Empty;
}

public class ProjectionDbContext(DbContextOptions<ProjectionDbContext> options) : DbContext(options)
{
    public DbSet<ProjectionUser> Users => Set<ProjectionUser>();
}

/// <summary>投影到“无无参构造类型”的回归验证（backend 启动时真实踩到）。</summary>
public class SqlSugarProjectionTests
{
    [Fact]
    public async Task 投影到带参构造的记录类型()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ProjectionDbContext(options);

            var items = await context.Users
                .OrderBy(user => user.Id)
                .Select(user => new ProjectedUser(user.Id, user.Name))
                .ToListAsync();

            Assert.Equal(2, items.Count);
            Assert.Equal(new ProjectedUser(1, "A"), items[0]);
            Assert.Equal(new ProjectedUser(2, "B"), items[1]);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 投影到带参构造类型的终结算子()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ProjectionDbContext(options);

            var first = await context.Users
                .OrderBy(user => user.Id)
                .Select(user => new ProjectedUser(user.Id, user.Name))
                .FirstAsync();

            Assert.Equal(new ProjectedUser(1, "A"), first);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<ProjectionDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-projection-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ProjectionDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new ProjectionDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO proj_users (Id, Name, Secret) VALUES (1, 'A', 's1')");
        client.Ado.ExecuteCommand("INSERT INTO proj_users (Id, Name, Secret) VALUES (2, 'B', 's2')");

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
