using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>left join 回归模型（对应 backend 的 Permission ⨝ LocalizedProperty）。</summary>
[Table("ljp_permissions")]
public class LjpPermission
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public int DisplayOrder { get; set; }
}

[Table("ljp_localized")]
public class LjpLocalized
{
    public int Id { get; set; }

    public int EntityId { get; set; }

    public string EntityType { get; set; } = string.Empty;

    public string PropertyName { get; set; } = string.Empty;

    public string Culture { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;
}

public class LeftJoinDbContext(DbContextOptions<LeftJoinDbContext> options) : DbContext(options)
{
    public DbSet<LjpPermission> Permissions => Set<LjpPermission>();

    public DbSet<LjpLocalized> Localized => Set<LjpLocalized>();
}

/// <summary>
/// <c>join … into … DefaultIfEmpty()</c>（左连接）会编译成 <c>GroupJoin</c>+<c>SelectMany</c>，
/// SqlSugar 不支持该形态（实测报“暂不支持查询运算符 'GroupJoin'”）；
/// 现整条链回退客户端求值（主源与内侧源分别物化后内存连接），语义与 EF 一致。
/// </summary>
public class SqlSugarLeftJoinTests
{
    [Fact]
    public async Task 左连接_无匹配行仍返回且值为空()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new LeftJoinDbContext(options);

            var query = from permission in context.Permissions.AsNoTracking()
                        join localized in context.Localized.AsNoTracking()
                                .Where(item => item.EntityType == "Permission"
                                               && item.PropertyName == "Name"
                                               && item.Culture == "zh-Hans")
                            on permission.Id equals localized.EntityId into group_
                        from localized in group_.DefaultIfEmpty()
                        orderby permission.DisplayOrder
                        select new
                        {
                            permission.Id,
                            permission.Name,
                            LocalizedName = localized == null ? null : localized.Value
                        };

            var rows = query.ToList();

            Assert.Equal(2, rows.Count);
            Assert.Equal("权限一", rows[0].LocalizedName);
            Assert.Null(rows[1].LocalizedName);   // 左连接：无多语言资源也要返回
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>矩阵组合：左连接与各种后续/终止算子的组合。</summary>
    [Fact]
    public async Task 左连接_与各算子组合()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new LeftJoinDbContext(options);

            var joined = from permission in context.Permissions.AsNoTracking()
                         join localized in context.Localized.AsNoTracking()
                                 .Where(item => item.EntityType == "Permission" && item.PropertyName == "Name")
                             on permission.Id equals localized.EntityId into group_
                         from localized in group_.DefaultIfEmpty()
                         select new { permission.Id, permission.Name, LocalizedName = localized == null ? null : localized.Value };

            Assert.Equal(2, joined.Count());
            Assert.True(joined.Any());
            Assert.Equal("p1", joined.OrderBy(row => row.Id).First().Name);

            // 取去重后的 Id 集合 + 分页投影
            var ids = joined.Select(row => row.Id).Distinct().OrderBy(id => id).ToList();
            Assert.Equal(2, ids.Count);

            var paged = joined.OrderBy(row => row.Id).Skip(0).Take(1).Select(row => row.Id).ToList();
            Assert.Equal([1], paged);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<LeftJoinDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-leftjoin-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<LeftJoinDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new LeftJoinDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO ljp_permissions (Id, Name, DisplayOrder) VALUES (1, 'p1', 1)");
        client.Ado.ExecuteCommand("INSERT INTO ljp_permissions (Id, Name, DisplayOrder) VALUES (2, 'p2', 2)");
        client.Ado.ExecuteCommand(
            "INSERT INTO ljp_localized (Id, EntityId, EntityType, PropertyName, Culture, Value) VALUES (1, 1, 'Permission', 'Name', 'zh-Hans', '权限一')");

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
