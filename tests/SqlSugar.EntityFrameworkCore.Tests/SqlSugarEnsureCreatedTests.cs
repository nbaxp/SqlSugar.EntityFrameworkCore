using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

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
}
