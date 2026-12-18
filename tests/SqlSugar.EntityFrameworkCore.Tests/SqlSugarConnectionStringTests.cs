using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 连接串 API（D5）：<c>Database.SetConnectionString</c> 在 SqlSugar 管线下无法生效
/// （连接配置在 <c>SqlSugarClient</c> 创建时固定），因此必须**明确报错**，不能静默无效。
/// </summary>
public class SqlSugarConnectionStringTests
{
    [Fact]
    public void SetConnectionString_明确报NotSupportedException()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            using var context = new IncludeDbContext(options);
            var configuredConnectionString = context.Database.GetConnectionString();

            var exception = Assert.Throws<NotSupportedException>(
                () => context.Database.SetConnectionString($"Data Source={databasePath}.other"));
            Assert.Contains("连接串", exception.Message, StringComparison.Ordinal);
            Assert.Equal(configuredConnectionString, context.Database.GetConnectionString());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void GetConnectionString_返回配置的连接串()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            using var context = new IncludeDbContext(options);
            Assert.Contains($"Data Source={databasePath}", context.Database.GetConnectionString(), StringComparison.Ordinal);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<IncludeDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-connection-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<IncludeDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;
        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
