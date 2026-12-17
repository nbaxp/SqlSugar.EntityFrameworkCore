using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 数据库 Facade 的关系型 API：
/// <c>GetConnectionString()</c> / <c>GetDbConnection()</c> / <c>GenerateCreateScript()</c> 均**已支持**
/// （Provider 注册了 <c>IRelationalConnection</c> 与 <c>IRelationalDatabaseCreator</c>）。ProviderName 属已支持项。
/// </summary>
public class SqlSugarDatabaseFacadeBoundaryTests
{
    [Fact]
    public async Task 关系型FacadeAPI_连接与建脚本均可用()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-facade-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;
        try
        {
            using (var context = new NaviDbContext(options))
            {
                context.Database.EnsureCreated();
            }

            await using var ctx = new NaviDbContext(options);

            // GetConnectionString / GetDbConnection
            Assert.Contains(databasePath, ctx.Database.GetConnectionString());
            var connection = ctx.Database.GetDbConnection();
            Assert.NotNull(connection);
            Assert.Contains(databasePath, connection.ConnectionString);
            Assert.NotNull(ctx.Database.ProviderName);

            // GenerateCreateScript：由 SqlSugar CodeFirst 生成建表脚本
            var script = ctx.Database.GenerateCreateScript();
            Assert.Contains("CREATE TABLE", script, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("navi_users", script, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
