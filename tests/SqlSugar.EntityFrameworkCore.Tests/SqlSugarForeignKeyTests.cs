using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 外键：SqlSugar CodeFirst 不生成 FK 约束 → Provider 按 EF 模型**补齐 FOREIGN KEY 约束**
/// （SQLite 不支持给已建表补 FK，故用原 DDL 重建；建表后表为空、无数据迁移风险），
/// 并在 SQLite 上开启 <c>foreign_keys</c> 强制。
/// </summary>
public class SqlSugarForeignKeyTests
{
    [Fact]
    public async Task 外键约束_已落到DDL_含级联()
    {
        var databasePath = CreateDatabase();
        try
        {
            var ddl = ReadDdl(databasePath);
            Assert.Contains("FOREIGN KEY", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("ON DELETE CASCADE", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("navi_user_roles", ddl, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    [Fact]
    public async Task 外键_数据库级级联删除_生效()
    {
        var databasePath = CreateDatabase();
        try
        {
            using (var client = NewClient(databasePath))
            {
                client.Ado.ExecuteCommand("INSERT INTO navi_roles (Id, Number) VALUES (1, 'admin')");
                client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (1, 'u1')");
                client.Ado.ExecuteCommand("INSERT INTO navi_user_roles (Id, UserId, RoleId) VALUES (1, 1, 1)");

                // 直接删父行：应由数据库的 ON DELETE CASCADE 删掉子行
                client.Ado.ExecuteCommand("DELETE FROM navi_users WHERE Id = 1");

                Assert.Equal(0, client.Ado.GetInt("SELECT COUNT(*) FROM navi_user_roles"));
            }
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    [Fact]
    public async Task 外键_引用不存在的父_被拒绝()
    {
        var databasePath = CreateDatabase();
        try
        {
            using var client = NewClient(databasePath);
            var exception = Assert.ThrowsAny<Exception>(
                () => client.Ado.ExecuteCommand("INSERT INTO navi_user_roles (Id, UserId, RoleId) VALUES (9, 999, 7)"));
            Assert.Contains("FOREIGN KEY", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(databasePath);
        }
    }

    [Fact]
    public async Task SQLServer_数据库级级联删除生效()
    {
        var baseConnection = Environment.GetEnvironmentVariable("WTA_PROBE_SQLSERVER");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            return;
        }

        var connection = $"{baseConnection.TrimEnd(';')};Database=WtaCascadeProbe_{Guid.NewGuid():N};";
        var options = new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar(connection, DbType.SqlServer)
            .Options;

        await using (var context = new NaviDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = connection,
            DbType = global::SqlSugar.DbType.SqlServer,
            IsAutoCloseConnection = true,
        });
        // Id 是自增列：让数据库生成，再查回（SQL Server 不能显式插 identity）
        client.Ado.ExecuteCommand("INSERT INTO navi_roles (Number) VALUES ('admin')");
        client.Ado.ExecuteCommand("INSERT INTO navi_users (Name) VALUES ('u1')");
        var roleId = client.Ado.GetInt("SELECT TOP 1 Id FROM navi_roles");
        var userId = client.Ado.GetInt("SELECT TOP 1 Id FROM navi_users");
        client.Ado.ExecuteCommand($"INSERT INTO navi_user_roles (UserId, RoleId) VALUES ({userId}, {roleId})");

        // 直接删父行：应由数据库的 ON DELETE CASCADE 删掉子行（SQL Server 上）
        client.Ado.ExecuteCommand($"DELETE FROM navi_users WHERE Id = {userId}");

        Assert.Equal(0, client.Ado.GetInt("SELECT COUNT(*) FROM navi_user_roles"));
    }

    private static string CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-fk-{Guid.NewGuid():N}.db");
        using (var context = new NaviDbContext(new DbContextOptionsBuilder<NaviDbContext>().UseSqlSugar($"Data Source={databasePath}").Options))
        {
            context.Database.EnsureCreated();
        }

        return databasePath;
    }

    private static SqlSugarClient NewClient(string databasePath) => new(new ConnectionConfig
    {
        ConnectionString = $"Data Source={databasePath};Foreign Keys=True",
        DbType = global::SqlSugar.DbType.Sqlite,
        IsAutoCloseConnection = true
    });

    private static string ReadDdl(string databasePath)
    {
        using var client = NewClient(databasePath);
        return string.Join(" || ", client.Ado.SqlQuery<string>("SELECT sql FROM sqlite_master WHERE type='table'"));
    }

    private static void Cleanup(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
