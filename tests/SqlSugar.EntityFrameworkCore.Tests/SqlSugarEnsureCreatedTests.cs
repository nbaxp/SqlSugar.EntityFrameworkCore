using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// <c>EnsureCreated</c> 的返回语义（EF 契约）：库/表已存在时返回 <c>false</c>，只有真正建表才返回 <c>true</c>。
/// 回归背景：backend <c>DataSeedHostedService</c> 依据该返回值决定是否播种；
/// 原实现恒返回 true，导致每次启动都重新播种并撞唯一索引
/// （实测 SQLite Error 19: UNIQUE constraint failed: Department.TenantId, Department.Number）。
/// </summary>
public class SqlSugarEnsureCreatedTests
{
    [Fact]
    public void EnsureCreated_首次为true_已存在为false()
    {
        // 建库路径的方言 SQL 必须集中在 SqlSugarDialect（原先 information_schema 查询散落在 Creator）。
        var databaseExists = SqlSugarDialect.DatabaseExistsQuery(DbType.MySql);
        Assert.NotNull(databaseExists);
        Assert.Equal(
            "SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @p0",
            databaseExists.Value.Sql);
        Assert.Equal("@p0", databaseExists.Value.ParameterName);
        Assert.Null(SqlSugarDialect.DatabaseExistsQuery(DbType.PostgreSQL));
        Assert.Null(SqlSugarDialect.DatabaseExistsQuery(DbType.SqlServer));
        Assert.Null(SqlSugarDialect.DatabaseExistsQuery(DbType.Sqlite));
        Assert.Null(SqlSugarDialect.DatabaseExistsQuery(DbType.Oracle));

        Assert.True(SqlSugarDialect.SupportsRestrictAndNoActionDeleteClause(DbType.MySql));
        Assert.False(SqlSugarDialect.SupportsRestrictAndNoActionDeleteClause(DbType.Oracle));
        Assert.Equal(
            "Data Source=x;Foreign Keys=True",
            SqlSugarDialect.EnsureForeignKeyEnforcement(DbType.Sqlite, "Data Source=x;", null));
        Assert.True(SqlSugarDialect.RequiresBigIntIdentity(DbType.Doris));
        Assert.False(SqlSugarDialect.RequiresBigIntIdentity(DbType.MySql));
        Assert.True(SqlSugarDialect.RequiresParenthesizedStringDefault(DbType.MySql));
        Assert.True(SqlSugarDialect.RequiresParenthesizedStringDefault(DbType.MySqlConnector));
        Assert.True(SqlSugarDialect.RequiresParenthesizedStringDefault(DbType.OceanBase));
        Assert.False(SqlSugarDialect.RequiresParenthesizedStringDefault(DbType.PostgreSQL));
        Assert.True(SqlSugarDialect.UsesBooleanLiteral(DbType.PostgreSQL));
        Assert.False(SqlSugarDialect.UsesBooleanLiteral(DbType.MySql));

        var dmClient = CreateProbeClient(DbType.Dm);
        SqlSugarDialect.ConfigureSqlSugarClient(dmClient, DbType.Dm, true);
        Assert.True(dmClient.CurrentConnectionConfig.MoreSettings!.TableEnumIsString);
        Assert.False(dmClient.CurrentConnectionConfig.MoreSettings.IsAutoToUpper);

        var kingbaseClient = CreateProbeClient(DbType.Kdbndp);
        SqlSugarDialect.ConfigureSqlSugarClient(kingbaseClient, DbType.Kdbndp, false);
        Assert.Equal(DbType.Oracle, kingbaseClient.CurrentConnectionConfig.MoreSettings!.DatabaseModel);

        foreach (var dbType in new[] { DbType.GaussDB, DbType.Doris })
        {
            var client = CreateProbeClient(dbType);
            SqlSugarDialect.ConfigureSqlSugarClient(client, dbType, false);
            Assert.True(client.CurrentConnectionConfig.MoreSettings!.DisableNvarchar);
        }

        var oracleClient = CreateProbeClient(DbType.Oracle);
        SqlSugarDialect.ConfigureSqlSugarClient(oracleClient, DbType.Oracle, false);

        var parameters = new[] { new SugarParameter(":Key", "v") };
        var rewritten = SqlSugarDialect.RewriteOracleBindParameters(
            "SELECT * FROM t WHERE k = :Key", parameters);
        Assert.Equal("SELECT * FROM t WHERE k = :p0", rewritten.Key);
        Assert.Equal(":p0", rewritten.Value[0].ParameterName);

        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-ensure-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ProjectionDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        try
        {
            using (var context = new ProjectionDbContext(options))
            {
                Assert.True(context.Database.EnsureCreated());
            }

            using (var context = new ProjectionDbContext(options))
            {
                Assert.False(context.Database.EnsureCreated());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    private static SqlSugarClient CreateProbeClient(DbType dbType)
        => new(new ConnectionConfig
        {
            DbType = dbType,
            ConnectionString = "Server=localhost;",
            IsAutoCloseConnection = true,
            MoreSettings = new ConnMoreSettings()
        });
}
