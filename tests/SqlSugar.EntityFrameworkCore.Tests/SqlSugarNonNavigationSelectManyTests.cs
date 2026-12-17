using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 非导航 <c>SelectMany(x =&gt; 另一查询)</c>（交叉 / 相关）：SqlSugar 无法把非导航选择器翻成 JOIN，
/// 由 Provider **客户端求值**（源物化后 LINQ-to-Objects）——**结果与 EFCore.Sqlite 一致**，属性能缺口（B）。
/// </summary>
public class SqlSugarNonNavigationSelectManyTests
{
    [Fact]
    public async Task 非导航SelectMany_交叉_结果正确且回退客户端()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 2 个用户 × 2 个角色 = 4 行
            var numbers = await context.Users
                .SelectMany(user => context.Roles)
                .Select(x => x.Number)
                .ToListAsync();

            Assert.Equal(4, numbers.Count);

            // 回退特征：多条 SELECT、无 JOIN（EF 走 CROSS JOIN 单条 SQL）
            Assert.DoesNotContain(logs, log => log.Contains("JOIN", StringComparison.OrdinalIgnoreCase));
            Assert.True(logs.Count(log => log.Contains("SELECT", StringComparison.OrdinalIgnoreCase)) >= 2);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 非导航SelectMany_相关_结果正确()
    {
        var (databasePath, options, _) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var numbers = await context.Users
                .SelectMany(user => context.Roles.Where(role => role.Id == user.Id))
                .Select(x => x.Number)
                .ToListAsync();

            Assert.Equal(["admin", "viewer"], numbers.OrderBy(number => number));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<NaviDbContext> Options, List<string> Logs) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-nnsm-{Guid.NewGuid():N}.db");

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
        client.Ado.ExecuteCommand("INSERT INTO navi_roles (Id, Number) VALUES (1, 'admin')");
        client.Ado.ExecuteCommand("INSERT INTO navi_roles (Id, Number) VALUES (2, 'viewer')");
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
