using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// <c>HasPrecision(18, 2)</c> 的建表映射：Provider 读取模型的精度注解
/// （EF 10 为 <c>Precision</c>/<c>Scale</c>），把列类型映射为 <c>decimal(18,2)</c>——
/// 应出现在建表脚本**与**实际建出的表结构里。
/// </summary>
public class SqlSugarHasPrecisionTests
{
    [Fact]
    public async Task HasPrecision_建表DDL与实际列类型_落到decimal精度()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-precision-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ConversionDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;
        try
        {
            using var context = new ConversionDbContext(options);
            context.Database.EnsureCreated();

            // ① 建表脚本（GenerateCreateScript）
            var script = context.Database.GenerateCreateScript();
            Assert.Contains("decimal(18,2)", script, StringComparison.OrdinalIgnoreCase);

            // ② 实际建出的表结构（sqlite_master 的原始 DDL；
            //    注意 SqlSugar 的 GetColumnInfosByTableName 会把类型归一化成 decimal，故直接查 DDL）
            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = global::SqlSugar.DbType.Sqlite,
                IsAutoCloseConnection = true
            });
            var tableSql = string.Join(" ", client.Ado.SqlQuery<string>(
                "SELECT sql FROM sqlite_master WHERE type='table' AND name='converted_orders'"));
            Assert.Contains("decimal(18,2)", tableSql, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
