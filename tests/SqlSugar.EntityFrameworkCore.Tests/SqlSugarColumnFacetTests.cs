using System.Text.RegularExpressions;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>EF 模型的列属性（可空性、长度、显式列类型）是否传递到 SqlSugar 建表。</summary>
public class SqlSugarColumnFacetTests
{
    [Fact]
    public void 可空性与长度映射到建表语句()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-facet-{Guid.NewGuid():N}.db");

        try
        {
            var options = new DbContextOptionsBuilder<FacetDbContext>()
                .UseSqlSugar($"Data Source={databasePath}")
                .Options;

            using (var context = new FacetDbContext(options))
            {
                Assert.True(context.Database.EnsureCreated());
            }

            var ddl = QueryScalar(databasePath, "SELECT sql FROM sqlite_master WHERE name = 'facet_users'");
            Assert.NotNull(ddl);

            // 可空 + 长度 50：不得出现 NOT NULL，且带长度
            var nickname = Regex.Match(ddl!, "\"Nickname\"[^,]*").Value;
            Assert.Contains("varchar(50)", nickname);
            Assert.DoesNotContain("NOT NULL", nickname);

            // 不可空：必须带 NOT NULL
            var name = Regex.Match(ddl!, "\"Name\"[^,]*").Value;
            Assert.Contains("NOT NULL", name);

            // 显式不限长（-1）：不得出现长度受限类型 varchar(N)
            var bio = Regex.Match(ddl!, "\"Bio\"[^,]*").Value;
            Assert.DoesNotContain("varchar(", bio);

            // 主键自增
            Assert.Contains("PRIMARY KEY", ddl);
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
