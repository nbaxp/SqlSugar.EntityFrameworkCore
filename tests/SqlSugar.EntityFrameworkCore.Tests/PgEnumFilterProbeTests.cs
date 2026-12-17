using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// PostgreSQL 下的枚举过滤探针：复现 42883（varchar 列 = 整型枚举参数）。
/// 需要环境变量 <c>WTA_PROBE_PG</c>（无 Database 段的 PG 连接串，例如
/// <c>Host=localhost;Port=5432;Username=postgres;Password=postgres;</c>）才执行；默认跳过。
/// 每次用一次性随机库，不碰既有库。
/// </summary>
public class PgEnumFilterProbeTests
{
    [Fact]
    public async Task 枚举相等过滤在PG上不报类型错()
    {
        var baseConn = Environment.GetEnvironmentVariable("WTA_PROBE_PG");
        if (string.IsNullOrWhiteSpace(baseConn))
        {
            return;
        }

        var database = $"WtaEnumProbe_{Guid.NewGuid():N}"[..24];
        var connection = $"{baseConn.TrimEnd(';')};Database={database};";

        var options = new DbContextOptionsBuilder<ConversionDbContext>()
            .UseSqlSugar(connection, DbType.PostgreSQL)
            .Options;

        await using (var context = new ConversionDbContext(options))
        {
            context.Database.EnsureCreated();
            context.Orders.Add(new ConvertedOrder
            {
                Title = "O1",
                Status = OrderStatus.Paid,
                Amount = 1m,
                CreatedAt = DateTime.UtcNow
            });
            await context.SaveChangesAsync();
        }

        await using (var context = new ConversionDbContext(options))
        {
            // 同步写入路径 + 可空转换列为 null：不得报 42804（SqlSugar 会把 null 参数定成 String）。
            context.Orders.Add(new ConvertedOrder
            {
                Title = "O2",
                Status = OrderStatus.New,
                Amount = 2m,
                CreatedAt = DateTime.UtcNow,
                ShippedAt = null
            });
            context.SaveChanges();
        }

        await using (var context = new ConversionDbContext(options))
        {
            var paid = await context.Orders.Where(order => order.Status == OrderStatus.Paid).ToListAsync();
            Assert.Single(paid);

            var shipped = await context.Orders.Where(order => order.Status == OrderStatus.Shipped).ToListAsync();
            Assert.Empty(shipped);

            // 对齐 EventCleaner 的形状：枚举相等 + DateTime 关系比较。
            var cutoff = DateTime.UtcNow.AddMinutes(5);
            var recent = await context.Orders
                .Where(order => order.Status == OrderStatus.Paid && order.CreatedAt < cutoff)
                .OrderBy(order => order.CreatedAt)
                .Take(10)
                .Select(order => order.Id)
                .ToListAsync();
            Assert.Single(recent);

            // 枚举集合（IN 列表）：严格类型下也不能被绑成整型。
            var statuses = new[] { OrderStatus.Paid };
            var byList = await context.Orders.Where(order => statuses.Contains(order.Status)).ToListAsync();
            Assert.Single(byList);
        }
    }
}
