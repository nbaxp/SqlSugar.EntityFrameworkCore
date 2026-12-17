using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

using DataTable = System.Data.DataTable;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 含 <see cref="NotMappedAttribute" /> 属性的实体：EF 模型里该属性不是列。
/// 回归背景（backend 接入时实测）：SqlSugar 的 CodeFirst 按 CLR 属性建列，
/// 若不忽略 EF 未映射的属性，会多建出 NOT NULL 列，插入时报
/// <c>SQLite Error 19: NOT NULL constraint failed: User.Password</c>。
/// </summary>
[Table("nm_users")]
public class NotMappedUser
{
    public int Id { get; set; }

    public string UserName { get; set; } = string.Empty;

    /// <summary>EF 显式忽略（属性特性形式）。</summary>
    [NotMapped]
    public string? Password { get; set; }

    /// <summary>EF 显式忽略（Fluent API 形式，见 <see cref="NotMappedDbContext" />）。</summary>
    public string? IgnoredByFluent { get; set; }

    /// <summary>导航属性同样不是列。</summary>
    public ICollection<NotMappedRole> Roles { get; set; } = [];
}

[Table("nm_roles")]
public class NotMappedRole
{
    public int Id { get; set; }

    public int UserId { get; set; }

    public string Name { get; set; } = string.Empty;
}

public class NotMappedDbContext(DbContextOptions<NotMappedDbContext> options) : DbContext(options)
{
    public DbSet<NotMappedUser> Users => Set<NotMappedUser>();

    public DbSet<NotMappedRole> Roles => Set<NotMappedRole>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NotMappedUser>().Ignore(user => user.IgnoredByFluent);
        modelBuilder.Entity<NotMappedUser>()
            .HasMany(user => user.Roles)
            .WithOne()
            .HasForeignKey(role => role.UserId);
    }
}

/// <summary>EF 未映射的 CLR 属性（[NotMapped] / Ignore() / 导航）不得建为列。</summary>
public class SqlSugarNotMappedPropertyTests
{
    [Fact]
    public async Task 未映射属性不建列_且不影响写入()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var columns = QueryColumns(databasePath, "nm_users");
            Assert.Contains("Id", columns);
            Assert.Contains("UserName", columns);
            Assert.DoesNotContain("Password", columns);
            Assert.DoesNotContain("IgnoredByFluent", columns);
            Assert.DoesNotContain("Roles", columns);

            await using (var context = new NotMappedDbContext(options))
            {
                var role = new NotMappedRole { Name = "admin" };
                var user = new NotMappedUser
                {
                    UserName = "u1",
                    Password = "secret",           // 仅内存字段，不入库
                    IgnoredByFluent = "also-memory",
                    Roles = [role]
                };
                context.Users.Add(user);
                Assert.Equal(2, await context.SaveChangesAsync());
            }

            // 取证：子表外键是否真的写入了父实体的自增主键
            Assert.Equal(QueryScalar(databasePath, "SELECT Id FROM nm_users"), QueryScalar(databasePath, "SELECT UserId FROM nm_roles"));
            await using (var context = new NotMappedDbContext(options))
            {
                var user = await context.Users.Include(item => item.Roles).SingleAsync();
                Assert.Equal("u1", user.UserName);
                Assert.Null(user.Password);
                Assert.Single(user.Roles);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<NotMappedDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-notmapped-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<NotMappedDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new NotMappedDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        return (databasePath, options);
    }

    private static List<string> QueryColumns(string databasePath, string tableName)
    {
        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        DataTable table = client.Ado.GetDataTable($"PRAGMA table_info({tableName})");
        return [.. table.Rows.Cast<System.Data.DataRow>().Select(row => (string)row["name"])];
    }

    private static string? QueryScalar(string databasePath, string sql)
    {
        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        return client.Ado.GetString(sql);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
