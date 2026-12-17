using Microsoft.EntityFrameworkCore;

using SqlSugar;
using SqlSugar.EntityFrameworkCore;
using SqlSugar.EntityFrameworkCore.Sample;

// 示例默认用 SQLite 临时文件跑通；真实使用改成目标库的 DbType + 连接串即可
// （如 SAMPLE_DBTYPE=dm / kdbndp / oscar，配合对应连接串）。
var dbType = Enum.TryParse<DbType>(Environment.GetEnvironmentVariable("SAMPLE_DBTYPE"), ignoreCase: true, out var parsed)
    ? parsed
    : DbType.Sqlite;
var connectionString = Environment.GetEnvironmentVariable("SAMPLE_CONNECTION")
    ?? $"Data Source={Path.Combine(Path.GetTempPath(), "sqlsugar-sample.db")}";

var options = new DbContextOptionsBuilder<SampleDbContext>()
    .UseSqlSugar(connectionString, dbType)
    .Options;

using var context = new SampleDbContext(options);
context.Database.EnsureDeleted();
context.Database.EnsureCreated();

context.Orders.AddRange(
    new Order { Code = "A-001", Amount = 99.5m, CreatedAt = DateTime.UtcNow },
    new Order { Code = "A-002", Amount = 199m, CreatedAt = DateTime.UtcNow });
context.SaveChanges();

var orders = context.Orders.OrderBy(order => order.Code).ToList();
Console.WriteLine($"查到 {orders.Count} 条：{string.Join(", ", orders.Select(order => $"{order.Code}={order.Amount}"))}");

using (var transaction = context.Database.BeginTransaction())
{
    context.Orders.Add(new Order { Code = "A-003", Amount = 1m, CreatedAt = DateTime.UtcNow });
    context.SaveChanges();
    transaction.Rollback();
}

Console.WriteLine($"回滚后剩余 {context.Orders.Count()} 条（应为 2）");
