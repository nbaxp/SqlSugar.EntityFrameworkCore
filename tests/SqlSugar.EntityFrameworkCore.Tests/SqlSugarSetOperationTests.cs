using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 集合运算下推：<c>Union</c> → SqlSugar <c>Union</c>（去重）；<c>Concat</c> → <c>UnionAll</c>（保留重复）。
/// 验证“确实下推为单条集合运算 SQL”+“结果正确”。SqlSugar 无 <c>Intersect</c>/<c>Except</c>，暂不支持。
/// </summary>
public class SqlSugarSetOperationTests
{
    [Fact]
    public async Task Union_去重_下推为UNION_结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var rows = await context.Users
                .Where(user => user.Id <= 2)
                .Union(context.Users.Where(user => user.Id >= 1))
                .ToListAsync();

            Assert.Equal(["u1", "u2"], rows.Select(row => row.Name).OrderBy(name => name));

            Assert.Single(logs, sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(logs, sql => SqlOf(sql).Contains("UNION", StringComparison.OrdinalIgnoreCase)
                                         && !SqlOf(sql).Contains("UNION ALL", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Concat_保留重复_下推为UNION_ALL_结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var rows = await context.Users
                .Where(user => user.Id <= 2)
                .Concat(context.Users.Where(user => user.Id >= 1))
                .ToListAsync();

            // 两侧各 2 行、全部重复 → Concat 保留 4 行（Union 会去重成 2 行）。
            Assert.Equal(4, rows.Count);
            Assert.Contains(logs, sql => SqlOf(sql).Contains("UNION ALL", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Union_标量投影_结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var numbers = await context.Roles
                .Where(role => role.Id == 1)
                .Select(role => role.Number)
                .Union(context.Roles.Select(role => role.Number))
                .ToListAsync();

            Assert.Equal(["admin", "viewer"], numbers.OrderBy(number => number));
            Assert.Single(logs, sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Union_后接Where与Select_下推且结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var names = await context.Users
                .Where(user => user.Id <= 2)
                .Union(context.Users.Where(user => user.Id >= 1))
                .Where(user => user.Id == 1)
                .Select(user => user.Name)
                .ToListAsync();

            Assert.Equal(["u1"], names);
            Assert.Contains(logs, sql => SqlOf(sql).Contains("UNION", StringComparison.OrdinalIgnoreCase));
            Assert.Single(logs, sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Union_后接OrderBy_结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var names = await context.Users
                .Where(user => user.Id <= 2)
                .Union(context.Users.Where(user => user.Id >= 2))
                .OrderByDescending(user => user.Id)
                .Select(user => user.Name)
                .ToListAsync();

            Assert.Equal(["u2", "u1"], names);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Union_链式_展平后结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var names = await context.Users
                .Where(user => user.Id == 1)
                .Union(context.Users.Where(user => user.Id == 2))
                .Union(context.Users.Where(user => user.Id == 1))
                .OrderBy(user => user.Id)
                .Select(user => user.Name)
                .ToListAsync();

            Assert.Equal(["u1", "u2"], names);
            Assert.Contains(logs, sql => SqlOf(sql).Contains("UNION", StringComparison.OrdinalIgnoreCase));
            Assert.Single(logs, sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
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
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-setop-{Guid.NewGuid():N}.db");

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
