using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>EF Core SaveChanges / 事务 在 SqlSugar 侧的验证。</summary>
public class SqlSugarSaveChangesTests
{
    [Fact]
    public async Task 新增_回填自增主键并按映射列写入()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new SaveChangesDbContext(options))
            {
                var user = new TrackedUser { Name = "Tom", Age = 20, Version = 1 };
                context.TrackedUsers.Add(user);

                var affected = await context.SaveChangesAsync();

                Assert.Equal(1, affected);
                Assert.True(user.Id > 0, "自增主键应回填到实体");
                Assert.Equal(EntityState.Unchanged, context.Entry(user).State);
            }

            Assert.Equal("Tom", QueryScalar(databasePath, "SELECT user_name FROM tracked_users LIMIT 1"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 更新_只写入被修改的列()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            int id;
            await using (var context = new SaveChangesDbContext(options))
            {
                var user = new TrackedUser { Name = "Tom", Age = 20, Version = 1 };
                context.TrackedUsers.Add(user);
                await context.SaveChangesAsync();
                id = user.Id;
            }

            // 绕过 EF 直接从库中改 Age：若更新写入了全部列，这个值会被实体里的旧值覆盖
            ExecuteScalar(databasePath, $"UPDATE tracked_users SET Age = 99 WHERE Id = {id}");

            await using (var context = new SaveChangesDbContext(options))
            {
                var user = await context.TrackedUsers.SingleAsync(x => x.Id == id);
                user.Name = "Jerry";

                Assert.Equal(1, await context.SaveChangesAsync());
            }

            Assert.Equal("Jerry", QueryScalar(databasePath, $"SELECT user_name FROM tracked_users WHERE Id = {id}"));
            Assert.Equal("99", QueryScalar(databasePath, $"SELECT Age FROM tracked_users WHERE Id = {id}"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 删除_按主键删除()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            int id;
            await using (var context = new SaveChangesDbContext(options))
            {
                var user = new TrackedUser { Name = "Tom", Age = 20, Version = 1 };
                context.TrackedUsers.Add(user);
                await context.SaveChangesAsync();
                id = user.Id;
            }

            await using (var context = new SaveChangesDbContext(options))
            {
                var user = await context.TrackedUsers.SingleAsync(x => x.Id == id);
                context.TrackedUsers.Remove(user);

                Assert.Equal(1, await context.SaveChangesAsync());
            }

            Assert.Equal("0", QueryScalar(databasePath, "SELECT COUNT(*) FROM tracked_users"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 并发冲突_抛出_DbUpdateConcurrencyException()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            int id;
            await using (var context = new SaveChangesDbContext(options))
            {
                var user = new TrackedUser { Name = "Tom", Age = 20, Version = 1 };
                context.TrackedUsers.Add(user);
                await context.SaveChangesAsync();
                id = user.Id;
            }

            await using (var context = new SaveChangesDbContext(options))
            {
                var user = await context.TrackedUsers.SingleAsync(x => x.Id == id);

                // 并发方把 Version 推走，使本方的 WHERE（Id + 原 Version）匹配不到行
                ExecuteScalar(databasePath, $"UPDATE tracked_users SET Version = 2 WHERE Id = {id}");

                user.Name = "Jerry";
                var exception = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
                Assert.Single(exception.Entries);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 显式事务_回滚丢弃写入_提交保留写入()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new SaveChangesDbContext(options))
            await using (var transaction = await context.Database.BeginTransactionAsync())
            {
                context.TrackedUsers.Add(new TrackedUser { Name = "RolledBack", Age = 1, Version = 1 });
                await context.SaveChangesAsync();
                await transaction.RollbackAsync();
            }

            Assert.Equal("0", QueryScalar(databasePath, "SELECT COUNT(*) FROM tracked_users"));

            await using (var context = new SaveChangesDbContext(options))
            await using (var transaction = await context.Database.BeginTransactionAsync())
            {
                context.TrackedUsers.Add(new TrackedUser { Name = "Committed", Age = 2, Version = 1 });
                await context.SaveChangesAsync();
                await transaction.CommitAsync();
            }

            Assert.Equal("1", QueryScalar(databasePath, "SELECT COUNT(*) FROM tracked_users"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 批量写入_单次保存自动包裹事务()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new SaveChangesDbContext(options))
            {
                context.TrackedUsers.AddRange(
                    new TrackedUser { Name = "A", Age = 1, Version = 1 },
                    new TrackedUser { Name = "B", Age = 2, Version = 1 },
                    new TrackedUser { Name = "C", Age = 3, Version = 1 });

                Assert.Equal(3, await context.SaveChangesAsync());
            }

            Assert.Equal("3", QueryScalar(databasePath, "SELECT COUNT(*) FROM tracked_users"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /*
    // [Fact]
    public async Task 自动事务_默认多行变更失败时整体回滚()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new SaveChangesDbContext(options))
            {
                context.TrackedUsers.Add(new TrackedUser { Name = "First", Age = 1, Version = 1 });
                context.TrackedUsers.Add(new TrackedUser { Name = null!, Age = 2, Version = 1 });

                var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
                Assert.IsType<SqliteException>(exception.InnerException);
            }

            // 默认 WhenNeeded：两条变更被包在事务里，第一条也一并回滚
            Assert.Equal("0", QueryScalar(databasePath, "SELECT COUNT(*) FROM tracked_users"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    public async Task 自动事务_Never_时不包事务可残留部分写入()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new SaveChangesDbContext(options))
            {
                context.Database.AutoTransactionBehavior = AutoTransactionBehavior.Never;
                context.TrackedUsers.Add(new TrackedUser { Name = "First", Age = 1, Version = 1 });
                context.TrackedUsers.Add(new TrackedUser { Name = null!, Age = 2, Version = 1 });

                var exception = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
                Assert.IsType<SqliteException>(exception.InnerException);
            }

            // Never：Provider 不开事务，第一条已落库
            Assert.Equal("1", QueryScalar(databasePath, "SELECT COUNT(*) FROM tracked_users"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    private static (string DatabasePath, DbContextOptions<SaveChangesDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-crud-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<SaveChangesDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using var context = new SaveChangesDbContext(options);
        context.Database.EnsureCreated();

        return (databasePath, options);
    }

    private static string? QueryScalar(string databasePath, string sql)
    {
        using var client = CreateClient(databasePath);
        return client.Ado.GetString(sql);
    }

    private static void ExecuteScalar(string databasePath, string sql)
    {
        using var client = CreateClient(databasePath);
        client.Ado.ExecuteCommand(sql);
    }

    private static SqlSugarClient CreateClient(string databasePath)
        => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
