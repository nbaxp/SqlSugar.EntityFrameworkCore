using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 写入命令条数特征化：与 EFCore 原生提供程序（一次 INSERT）对照，Provider 在哪些情形仍会多发一条命令。
/// 命令数经 <see cref="SqlSugarClientProvider.SqlLogHookInvocations" /> 统计。
/// </summary>
/// <remarks>
/// 已消除的：
/// - 枚举转换列（模型全枚举转字符串时 <c>TableEnumIsString</c> 让 SqlSugar 直接写字符串）。
/// - 已是 UTC 的 DateTime 转换列（转换后与原值相同 → 不补写）。
/// 残留的（仍为 2 条）：
/// - **本地时间（Kind=Local）的 DateTime**：SqlSugar 无对应开关，必须插入后再补一条 UPDATE 写 UTC。
/// - **空 Guid 主键**：SqlSugar 会把 Guid.Empty 改写成随机 Guid，必须插入后再修正回 Guid.Empty。
/// </remarks>
public class SqlSugarWriteCommandCountTests
{
    [Fact]
    public async Task 插入_已是UTC的DateTime_一条命令()
        => Assert.Equal(1, await CountConversionInsert(localDateTime: false));

    [Fact]
    public async Task 插入_本地时间的DateTime_两条命令()
        => Assert.Equal(2, await CountConversionInsert(localDateTime: true));

    [Fact]
    public async Task 插入_空Guid主键_两条命令()
    {
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(Path.GetTempPath(), $"wta-wcc-guid-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<EmptyGuidKeyDbContext>().UseSqlSugar($"Data Source={path}").Options;
        try
        {
            using (var setup = new EmptyGuidKeyDbContext(options))
            {
                setup.Database.EnsureCreated();
            }

            await using var context = new EmptyGuidKeyDbContext(options);
            var before = SqlSugarClientProvider.SqlLogHookInvocations;
            context.Tenants.Add(new HostTenant { Id = Guid.Empty, Number = "host" });
            await context.SaveChangesAsync();

            Assert.Equal(2, SqlSugarClientProvider.SqlLogHookInvocations - before);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static async Task<int> CountConversionInsert(bool localDateTime)
    {
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(Path.GetTempPath(), $"wta-wcc-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ConversionDbContext>().UseSqlSugar($"Data Source={path}").Options;
        try
        {
            using (var setup = new ConversionDbContext(options))
            {
                setup.Database.EnsureCreated();
            }

            await using var context = new ConversionDbContext(options);
            var before = SqlSugarClientProvider.SqlLogHookInvocations;
            context.Orders.Add(new ConvertedOrder
            {
                Title = "A",
                Status = OrderStatus.Paid,
                Amount = 1m,
                CreatedAt = localDateTime ? new DateTime(2026, 1, 1, 8, 0, 0, DateTimeKind.Local) : DateTime.UtcNow
            });
            await context.SaveChangesAsync();

            return SqlSugarClientProvider.SqlLogHookInvocations - before;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}
