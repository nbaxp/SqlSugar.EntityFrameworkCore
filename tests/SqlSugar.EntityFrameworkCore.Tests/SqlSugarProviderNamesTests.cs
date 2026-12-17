using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// <c>sqlsugar-&lt;dbtype&gt;</c> 前缀解析：<c>sqlsugar-</c> 只表示“用 SqlSugar”，
/// 后缀按 SqlSugar <see cref="DbType" /> 枚举名解析（新增方言不需要改库与宿主代码）。
/// </summary>
public class SqlSugarProviderNamesTests
{
    [Theory]
    [InlineData("sqlsugar-sqlite", DbType.Sqlite)]
    [InlineData("sqlsugar-mysql", DbType.MySql)]
    [InlineData("sqlsugar-sqlserver", DbType.SqlServer)]
    [InlineData("sqlsugar-postgresql", DbType.PostgreSQL)]
    [InlineData("sqlsugar-oracle", DbType.Oracle)]
    [InlineData("SQLSUGAR-SQLSERVER", DbType.SqlServer)]
    [InlineData("sqlsugar-postgres", DbType.PostgreSQL)]
    [InlineData("sqlsugar-npgsql", DbType.PostgreSQL)]
    [InlineData("sqlsugar-mssql", DbType.SqlServer)]
    public void 前缀解析_映射到数据库类型(string providerName, DbType expected)
    {
        Assert.True(SqlSugarProviderNames.TryParse(providerName, out var dbType));
        Assert.Equal(expected, dbType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sqlite")]
    [InlineData("sqlserver")]
    [InlineData("sqlsugar-")]
    [InlineData("sqlsugar-unknown-db")]
    public void 非SqlSugar前缀或未知类型_返回false(string? providerName)
    {
        Assert.False(SqlSugarProviderNames.TryParse(providerName, out _));
    }

    [Fact]
    public void Matches_只认前缀()
    {
        Assert.True(SqlSugarProviderNames.Matches("sqlsugar-sqlite"));
        Assert.True(SqlSugarProviderNames.Matches("SqlSugar-MySql"));
        Assert.False(SqlSugarProviderNames.Matches("sqlite"));
        Assert.False(SqlSugarProviderNames.Matches(null));

        // 只有前缀、没有类型：Matches 为 true（确实是 SqlSugar），但 TryParse 失败
        Assert.True(SqlSugarProviderNames.Matches("sqlsugar-"));
        Assert.False(SqlSugarProviderNames.TryParse("sqlsugar-", out _));
    }
}
