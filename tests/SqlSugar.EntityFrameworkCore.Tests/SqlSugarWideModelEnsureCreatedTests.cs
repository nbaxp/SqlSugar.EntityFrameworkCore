using System.Data;
using System.Text;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 宽模型建库：多实体、复合主键、外键、唯一索引、精度、枚举、不限长文本一次建全；
/// 并保持 <c>EnsureCreated</c> 的 EF 返回语义（首次 true、已存在 false）。
/// </summary>
/// <remarks>
/// 覆盖原先只存在于宿主集成测试（真实 backend 模型）里的建表能力断言，迁入后宿主不再承担 provider 契约验证。
/// </remarks>
public class SqlSugarWideModelEnsureCreatedTests
{
    [Fact]
    public void 宽模型_一次建全表_二次调用返回false()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-wide-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<WideModelDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        try
        {
            using (var context = new WideModelDbContext(options))
            {
                Assert.True(context.Database.EnsureCreated());
            }

            using (var context = new WideModelDbContext(options))
            {
                Assert.False(context.Database.EnsureCreated());

                var script = ReadSchemaScript(context);
                Assert.Contains("WideOrderItem", script, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("FOREIGN KEY", script, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("UNIQUE", script, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    /*
    // [Fact]
    private void 宽模型_外键与唯一索引_在库中生效()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-widefk-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<WideModelDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        try
        {
            using var context = new WideModelDbContext(options);
            context.Database.EnsureCreated();

            var tenantId = Guid.NewGuid();
            context.Orders.Add(new WideOrder { TenantId = tenantId, Code = "A", CreatedAt = DateTime.UtcNow });
            context.SaveChanges();

            // 唯一索引（TenantId + Code）应拒绝重复值；异常按 EF 契约包装为 DbUpdateException。
            context.Orders.Add(new WideOrder { TenantId = tenantId, Code = "A", CreatedAt = DateTime.UtcNow });
            var exception = Assert.Throws<DbUpdateException>(() => context.SaveChanges());
            Assert.Contains("UNIQUE", exception.InnerException?.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
    */

    private static string ReadSchemaScript(DbContext context)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            connection.Open();
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE type IN ('table','index') AND sql IS NOT NULL";
        var builder = new StringBuilder();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            builder.AppendLine(reader.GetString(0));
        }

        return builder.ToString();
    }
}
