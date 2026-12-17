using System.Text.RegularExpressions;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// **Fluent** 列属性映射（`modelBuilder.Entity&lt;T&gt;().Property(x =&gt; x.Y).HasMaxLength(n)`）——
/// backend 用的是 fluent API（83 处 `HasMaxLength`），而原有 facet 测试只覆盖了 `[MaxLength]` 特性。
/// 两者在 EF 模型里归一为同一处元数据，但按“每个功能都要有对应测试”的原则必须显式锁住。
/// </summary>
public class SqlSugarFluentFacetTests
{
    [Fact]
    public void Fluent_HasMaxLength_映射到建表长度()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-fluent-{Guid.NewGuid():N}.db");

        try
        {
            var options = new DbContextOptionsBuilder<FluentFacetDbContext>()
                .UseSqlSugar($"Data Source={databasePath}")
                .Options;

            using (var context = new FluentFacetDbContext(options))
            {
                Assert.True(context.Database.EnsureCreated());
            }

            var ddl = QueryScalar(databasePath, "SELECT sql FROM sqlite_master WHERE name = 'fluent_users'");
            Assert.NotNull(ddl);

            var nickname = Regex.Match(ddl!, "\"Nickname\"[^,]*").Value;
            Assert.Contains("varchar(32)", nickname);

            // 未配置长度 → 不应带长度
            var name = Regex.Match(ddl!, "\"Name\"[^,]*").Value;
            Assert.DoesNotContain("varchar(32)", name);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    private static string? QueryScalar(string databasePath, string sql)
    {
        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        return client.Ado.GetString(sql);
    }
}

[System.ComponentModel.DataAnnotations.Schema.Table("fluent_users")]
public class FluentUser
{
    public int Id { get; set; }

    public string? Nickname { get; set; }

    public string Name { get; set; } = string.Empty;
}

public class FluentFacetDbContext(DbContextOptions<FluentFacetDbContext> options) : DbContext(options)
{
    public DbSet<FluentUser> FluentUsers => Set<FluentUser>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FluentUser>().Property(user => user.Nickname).HasMaxLength(32);
    }
}
