using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// ADO.NET 与 EF Core 在**同一事务**中操作（<c>DbContextOptionsBuilder.UseSqlSugar(connection)</c>
/// 共用连接 + <c>Database.UseTransactionAsync(transaction)</c> 共用事务）。
/// </summary>
public class SqlSugarSharedTransactionTests
{
    [Fact]
    public async Task AdoNet与EFCore_共用一个事务_提交()
    {
        var databasePath = CreateSchema(out var connectionString, out var options);
        var cancellationToken = CancellationToken.None;
        try
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            // ① 原始 ADO.NET 命令（同一事务）
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO navi_users (Id, Name) VALUES (1, 'ado')";
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            // ② EF Core 命令（同一连接 + 同一事务）
            var sharedOptions = new DbContextOptionsBuilder<NaviDbContext>()
                .UseSqlSugar(connection, DbType.Sqlite)
                .Options;
            await using (var context = new NaviDbContext(sharedOptions))
            {
                await context.Database.UseTransactionAsync(transaction, cancellationToken);
                context.Users.Add(new NaviUser { Name = "ef" });
                await context.SaveChangesAsync(cancellationToken);
            }

            // ③ 由调用方提交
            await transaction.CommitAsync(cancellationToken);

            using var verify = new NaviDbContext(options);
            var names = await verify.Users.OrderBy(user => user.Id).Select(user => user.Name).ToListAsync(cancellationToken);
            Assert.Equal(["ado", "ef"], names);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task AdoNet与EFCore_共用一个事务_回滚()
    {
        var databasePath = CreateSchema(out var connectionString, out var options);
        var cancellationToken = CancellationToken.None;
        try
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO navi_users (Id, Name) VALUES (1, 'ado')";
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            var sharedOptions = new DbContextOptionsBuilder<NaviDbContext>()
                .UseSqlSugar(connection, DbType.Sqlite)
                .Options;
            await using (var context = new NaviDbContext(sharedOptions))
            {
                await context.Database.UseTransactionAsync(transaction, cancellationToken);
                context.Users.Add(new NaviUser { Name = "ef" });
                await context.SaveChangesAsync(cancellationToken);
            }

            // 由调用方回滚 → 两边的写入都应丢弃
            await transaction.RollbackAsync(cancellationToken);

            using var verify = new NaviDbContext(options);
            Assert.Equal(0, await verify.Users.CountAsync(cancellationToken));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static string CreateSchema(out string connectionString, out DbContextOptions<NaviDbContext> options)
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-shared-{Guid.NewGuid():N}.db");
        connectionString = $"Data Source={databasePath}";
        options = new DbContextOptionsBuilder<NaviDbContext>().UseSqlSugar(connectionString).Options;
        using (var context = new NaviDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        return databasePath;
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
