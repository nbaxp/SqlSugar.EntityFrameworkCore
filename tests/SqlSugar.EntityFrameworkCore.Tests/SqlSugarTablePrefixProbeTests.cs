using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>前缀探针共享实体：无 [Table]，原始表名即 CLR 类型名。</summary>
public class PrefixSharedEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

/// <summary>前缀探针上下文 A：实体映射为 PrefixDbContextA_PrefixSharedEntity。</summary>
public class PrefixDbContextA(DbContextOptions<PrefixDbContextA> options) : DbContext(options)
{
    public DbSet<PrefixSharedEntity> Entities => Set<PrefixSharedEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<PrefixSharedEntity>().ToTable(TableName);
    }

    public static string TableName => nameof(PrefixDbContextA) + "_" + nameof(PrefixSharedEntity);
}

/// <summary>前缀探针上下文 B：实体映射为 PrefixDbContextB_PrefixSharedEntity（与 A 同库）。</summary>
public class PrefixDbContextB(DbContextOptions<PrefixDbContextB> options) : DbContext(options)
{
    public DbSet<PrefixSharedEntity> Entities => Set<PrefixSharedEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<PrefixSharedEntity>().ToTable(TableName);
    }

    public static string TableName => nameof(PrefixDbContextB) + "_" + nameof(PrefixSharedEntity);
}

/// <summary>
/// 【探针】验证 SqlSugar 路线下，同一 CLR 实体类型经**前缀表名**在多个 DbContext 中
/// 独立建表、独立查询，互不覆盖。
/// <para>
/// 机制：<c>SqlSugarClientProvider</c> 按上下文类型设置 <c>ConnectionConfig.ConfigId</c>；
/// SqlSugar 全局 EntityInfo 缓存 key 含 ConfigId（见 EntityMaintenance._GetEntityInfo），
/// 故每个上下文类型独占一缓存分区，各自 EntityNameService 解析出各自的前缀表名。
/// </para>
/// <para>
/// 判别：两上下文同名实体、同一库、主键同为 1——若 AS/ConfigId 隔离失效，
/// 后查的上下文会命中先查上下文缓存的表名，读到对方数据（'B'）而非自己插入的 'A'。
/// </para>
/// </summary>
public class SqlSugarTablePrefixProbeTests
{
    [Fact]
    public void 单上下文_前缀建表名生效_原名表不存在()
    {
        SqliteConnection.ClearAllPools();
        var path = CreatePath("prefix-single");
        var options = new DbContextOptionsBuilder<PrefixDbContextA>().UseSqlSugar($"Data Source={path}").Options;
        try
        {
            using (var context = new PrefixDbContextA(options))
            {
                Assert.True(context.Database.EnsureCreated());
            }

            var tables = ListTables(path);
            Assert.Contains(PrefixDbContextA.TableName, tables);
            // 未加前缀的原始表名不得存在
            Assert.DoesNotContain(nameof(PrefixSharedEntity), tables);
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    [Fact]
    public void 同一实体跨上下文_前缀建表与查询互不覆盖()
    {
        SqliteConnection.ClearAllPools();
        var path = CreatePath("prefix-cross");
        var optionsA = new DbContextOptionsBuilder<PrefixDbContextA>().UseSqlSugar($"Data Source={path}").Options;
        var optionsB = new DbContextOptionsBuilder<PrefixDbContextB>().UseSqlSugar($"Data Source={path}").Options;
        try
        {
            // A 走建表路径（EntityNameService 无缓存，解析出 A 前缀表名）
            using (var context = new PrefixDbContextA(optionsA))
            {
                Assert.True(context.Database.EnsureCreated());
            }

            // B 表用 raw SQL 建：同库已有表时 EnsureCreated 返回 false 且不补建
            Exec(path, $"CREATE TABLE \"{PrefixDbContextB.TableName}\" (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL)");

            var tables = ListTables(path);
            Assert.Contains(PrefixDbContextA.TableName, tables);
            Assert.Contains(PrefixDbContextB.TableName, tables);

            // B 先查询：写入 B 表并读回，若缓存未被 ConfigId 隔离，这会污染同名实体类型的表名缓存
            using (var context = new PrefixDbContextB(optionsB))
            {
                context.Entities.Add(new PrefixSharedEntity { Id = 1, Name = "B" });
                context.SaveChanges();
                Assert.Equal("B", context.Entities.Single(e => e.Id == 1).Name);
            }

            // A 后查询：必须读 A 表（'A'），不得命中 B 的表名缓存（否则读到 'B'）
            using (var context = new PrefixDbContextA(optionsA))
            {
                context.Entities.Add(new PrefixSharedEntity { Id = 1, Name = "A" });
                context.SaveChanges();
                Assert.Equal("A", context.Entities.Single(e => e.Id == 1).Name);
            }
        }
        finally
        {
            DeleteDatabase(path);
        }
    }

    private static string CreatePath(string tag)
        => Path.Combine(Path.GetTempPath(), $"wta-{tag}-{Guid.NewGuid():N}.db");

    private static void DeleteDatabase(string path)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static List<string> ListTables(string path)
    {
        using var client = NewClient(path);
        return client.Ado.SqlQuery<string>("SELECT name FROM sqlite_master WHERE type='table'");
    }

    private static void Exec(string path, string sql)
    {
        using var client = NewClient(path);
        client.Ado.ExecuteCommand(sql);
    }

    private static SqlSugarClient NewClient(string path)
        => new(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
        });
}
