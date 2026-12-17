using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 终结算子 <c>Contains(item)</c>：**实体**形状下推为 SQL（按主键 <c>WHERE</c> + <c>Any</c>），
/// 不再把整表取回内存；标量投影形状仍走客户端兜底（SqlSugar 不能在投影后再过滤）。
/// </summary>
public class SqlSugarContainsPushdownTests
{
    [Fact]
    public async Task Contains实体_下推为单条SELECT且结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);
            var user = await context.Users.AsNoTracking().SingleAsync(item => item.Id == 2);

            logs.Clear();
            var contains = await context.Users.ContainsAsync(user);

            Assert.True(contains);
            Assert.Single(logs, sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Contains实体_不存在_返回false()
    {
        var (databasePath, options, _) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);
            var contains = await context.Users.ContainsAsync(new NaviUser { Id = 999, Name = "nope" });
            Assert.False(contains);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Contains标量投影_仍可用()
    {
        var (databasePath, options, _) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            Assert.True(await context.Users.Select(user => user.Name).ContainsAsync("u1"));
            Assert.False(await context.Users.Select(user => user.Name).ContainsAsync("nope"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static string SqlOf(string logEntry)
        => logEntry.Replace("Executing SqlSugar command: ", string.Empty).Trim();

    private static (string DatabasePath, DbContextOptions<NaviDbContext> Options, List<string> Logs) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-contains-{Guid.NewGuid():N}.db");

        var logs = new List<string>();
        var options = new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .UseLoggerFactory(new CollectingLoggerFactory(logs))
            .Options;

        using (var context = new NaviDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (1, 'u1')");
        client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (2, 'u2')");

        logs.Clear();
        return (databasePath, options, logs);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }

    private sealed class CollectingLoggerFactory(List<string> logs) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new CollectingLogger(logs);

        public void Dispose()
        {
        }

        private sealed class CollectingLogger(List<string> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => logs.Add(formatter(state, exception));
        }
    }
}
