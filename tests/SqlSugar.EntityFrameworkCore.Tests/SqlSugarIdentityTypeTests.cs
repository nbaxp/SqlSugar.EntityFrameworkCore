using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

[Table("long_keys")]
public class LongKeyEntity
{
    public long Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

public class LongKeyDbContext(DbContextOptions<LongKeyDbContext> options) : DbContext(options)
{
    public DbSet<LongKeyEntity> Items => Set<LongKeyEntity>();
}

/// <summary>
/// <c>long</c> 自增主键在 **SQLite** 上**不可用**（**SqlSugar 的默认行为**：它把 <c>long</c> 映射为 <c>bigint</c>，
/// 而 SQLite 的 <c>AUTOINCREMENT</c> 只允许出现在 <c>INTEGER PRIMARY KEY</c> 上）。
/// Provider **不写数据库特定兜底**，留待 SqlSugar 修复；作为已知限制记录（见 README）。
/// <c>int</c> 自增不受影响（SqlSugar 把 <c>int</c> 映射为 <c>integer</c>）。
/// </summary>
public class SqlSugarIdentityTypeTests
{
    [Fact]
    public async Task Long自增主键_SQLite_建表失败_特征化()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-longid-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<LongKeyDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;
        try
        {
            var exception = Assert.ThrowsAny<Exception>(() =>
            {
                using var context = new LongKeyDbContext(options);
                context.Database.EnsureCreated();
            });

            Assert.Contains("AUTOINCREMENT", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
