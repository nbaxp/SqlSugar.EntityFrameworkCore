using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

// ===== 多对多（跳过导航）模型 =====

public class M2MUser
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<M2MRole> Roles { get; set; } = [];
}

public class M2MRole
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<M2MUser> Users { get; set; } = [];
}

public class M2MDbContext(DbContextOptions<M2MDbContext> options) : DbContext(options)
{
    public DbSet<M2MUser> Users => Set<M2MUser>();

    public DbSet<M2MRole> Roles => Set<M2MRole>();
}

/// <summary>
/// 多对多（**跳过导航**）：本 Provider **建表即失败**——无法为 EF 的共享类型联接表建表
/// （其 CLR 类型是 <c>Dictionary&lt;string,object&gt;</c>），Provider **明确报错**（不支持共享类型）。
/// EFCore.Sqlite 支持（`SelectMany` / `Include` 均可，实测）。backend 用**显式连接实体**建模多对多，不受影响。
/// </summary>
public class SqlSugarSkipNavigationTests
{
    [Fact]
    public async Task 跳过导航_建表即失败_特征化()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-m2m-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<M2MDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;
        try
        {
            var exception = Assert.ThrowsAny<Exception>(() =>
            {
                using var context = new M2MDbContext(options);
                context.Database.EnsureCreated();
            });

            Assert.Contains("不支持共享类型", exception.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
