using System.Data;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// <c>IsAutoCloseConnection=false</c> 下的连接/事务生命周期：
/// 连接保持打开并可复用、事务可提交/回滚、枚举期间再查询不报错、<c>CanConnect</c> 可用。
/// </summary>
public class SqlSugarAutoCloseTests
{
    [Fact]
    public async Task 关闭自动开连接_连接保持打开且复用同一实例()
    {
        var databasePath = NewPath();
        try
        {
            await using var context = new NaviDbContext(CreateOptions(databasePath));
            context.Database.EnsureCreated();

            context.Users.Add(new NaviUser { Name = "a" });
            await context.SaveChangesAsync();

            var connection = context.Database.GetDbConnection();
            Assert.Equal(ConnectionState.Open, connection.State);

            // 再查询仍复用同一连接实例、且保持打开
            _ = await context.Users.ToListAsync();
            Assert.Same(connection, context.Database.GetDbConnection());
            Assert.Equal(ConnectionState.Open, connection.State);
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    [Fact]
    public async Task 关闭自动开连接_事务提交保留写入()
    {
        var databasePath = NewPath();
        try
        {
            await using var context = new NaviDbContext(CreateOptions(databasePath));
            context.Database.EnsureCreated();

            await using (var transaction = await context.Database.BeginTransactionAsync())
            {
                context.Users.Add(new NaviUser { Name = "commit" });
                await context.SaveChangesAsync();
                await transaction.CommitAsync();
            }

            Assert.Equal(1, await context.Users.CountAsync(user => user.Name == "commit"));
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    [Fact]
    public async Task 关闭自动开连接_事务回滚丢弃写入()
    {
        var databasePath = NewPath();
        try
        {
            await using var context = new NaviDbContext(CreateOptions(databasePath));
            context.Database.EnsureCreated();

            await using (var transaction = await context.Database.BeginTransactionAsync())
            {
                context.Users.Add(new NaviUser { Name = "rollback" });
                await context.SaveChangesAsync();
                await transaction.RollbackAsync();
            }

            Assert.Equal(0, await context.Users.CountAsync());
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    [Fact]
    public async Task 关闭自动开连接_枚举期间再查询不报错()
    {
        var databasePath = NewPath();
        try
        {
            await using var context = new NaviDbContext(CreateOptions(databasePath));
            context.Database.EnsureCreated();
            context.Users.AddRange(new NaviUser { Name = "u1" }, new NaviUser { Name = "u2" });
            await context.SaveChangesAsync();

            var names = new List<string>();
            await foreach (var user in context.Users.AsAsyncEnumerable())
            {
                names.Add(user.Name);

                // 枚举过程中再发起查询：真流式会占用连接/reader 而报 NRE；物化后应安全。
                _ = await context.Users.CountAsync();
            }

            Assert.Equal(["u1", "u2"], names.OrderBy(name => name));
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    [Fact]
    public async Task 关闭自动开连接_CanConnect为真()
    {
        var databasePath = NewPath();
        try
        {
            await using var context = new NaviDbContext(CreateOptions(databasePath));
            context.Database.EnsureCreated();

            Assert.True(context.Database.CanConnect());
            Assert.True(await context.Database.CanConnectAsync());
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    private static DbContextOptions<NaviDbContext> CreateOptions(string databasePath)
        => new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar($"Data Source={databasePath}", DbType.Sqlite, isAutoCloseConnection: false)
            .Options;

    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"wta-sugar-autoclose-{Guid.NewGuid():N}.db");

    private static void Cleanup(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
