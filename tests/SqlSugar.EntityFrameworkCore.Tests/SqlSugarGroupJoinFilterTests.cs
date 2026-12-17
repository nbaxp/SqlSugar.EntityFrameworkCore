using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>带全局过滤器的模型：<c>GjfOrder.IsDeleted</c> 由软删过滤器屏蔽。</summary>
[Table("gjf_users")]
public class GjfUser
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<GjfOrder> Orders { get; set; } = [];
}

[Table("gjf_orders")]
public class GjfOrder
{
    public int Id { get; set; }

    public int UserId { get; set; }

    public int Amount { get; set; }

    public bool IsDeleted { get; set; }
}

public class GjfDbContext(DbContextOptions<GjfDbContext> options) : DbContext(options)
{
    public DbSet<GjfUser> Users => Set<GjfUser>();

    public DbSet<GjfOrder> Orders => Set<GjfOrder>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GjfUser>()
            .HasMany(user => user.Orders)
            .WithOne()
            .HasForeignKey(order => order.UserId);

        modelBuilder.Entity<GjfOrder>().HasQueryFilter(order => !order.IsDeleted);
    }
}

/// <summary>
/// <c>GroupJoin</c> 的**内层实体带全局过滤器**：过滤器须**并入相关子查询**（SqlSugar 子查询不自动携带 EF 过滤器），
/// 否则计数会偏大。
/// </summary>
public class SqlSugarGroupJoinFilterTests
{
    [Fact]
    public async Task GroupJoin_内层带全局过滤器_并入子查询_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new GjfDbContext(options);

            var rows = await context.Users
                .GroupJoin(
                    context.Orders,
                    user => user.Id,
                    order => order.UserId,
                    (user, orders) => new { user.Name, Count = orders.Count() })
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.Equal(1, rows.Single(row => row.Name == "u1").Count);   // 已删的订单不计
            Assert.Equal(1, rows.Single(row => row.Name == "u2").Count);

            var selects = logs.Count(sql => sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs)}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupJoin_内侧忽略过滤器_并入子查询_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new GjfDbContext(options);

            var rows = await context.Users
                .GroupJoin(
                    context.Orders.IgnoreQueryFilters(),
                    user => user.Id,
                    order => order.UserId,
                    (user, orders) => new { user.Name, Count = orders.Count() })
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.Equal(2, rows.Single(row => row.Name == "u1").Count);   // 忽略过滤器后含已删
            Assert.Equal(1, rows.Single(row => row.Name == "u2").Count);

            var selects = logs.Count(sql => sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs)}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<GjfDbContext> Options, List<string> Logs) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-gjfilter-{Guid.NewGuid():N}.db");

        var logs = new List<string>();
        var options = new DbContextOptionsBuilder<GjfDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .UseLoggerFactory(new CollectingLoggerFactory(logs))
            .Options;

        using (var context = new GjfDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO gjf_users (Id, Name) VALUES (1, 'u1')");
        client.Ado.ExecuteCommand("INSERT INTO gjf_users (Id, Name) VALUES (2, 'u2')");
        client.Ado.ExecuteCommand("INSERT INTO gjf_orders (Id, UserId, Amount, IsDeleted) VALUES (1, 1, 100, 0)");
        client.Ado.ExecuteCommand("INSERT INTO gjf_orders (Id, UserId, Amount, IsDeleted) VALUES (2, 1, 50, 1)");
        client.Ado.ExecuteCommand("INSERT INTO gjf_orders (Id, UserId, Amount, IsDeleted) VALUES (3, 2, 70, 0)");

        logs.Clear();
        return (databasePath, options, logs);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }

    /// <summary>SQL 日志收集器（分类 = Provider 的 Database.Command）。</summary>
    private sealed class CollectingLoggerFactory(List<string> logs) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new CollectingLogger(logs, categoryName);

        public void Dispose()
        {
        }
    }

    private sealed class CollectingLogger(List<string> logs, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (categoryName == "SqlSugar.EntityFrameworkCore.Database.Command")
            {
                logs.Add(formatter(state, exception)
                    .Replace("Executing SqlSugar command: ", string.Empty, StringComparison.Ordinal)
                    .Trim());
            }
        }
    }
}
