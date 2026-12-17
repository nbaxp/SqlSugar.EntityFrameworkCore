using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

[Table("probe_parent")]
public class ProbeParent
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Bio { get; set; }
}

[Table("probe_child")]
public class ProbeChild
{
    public int Id { get; set; }

    public int ParentId { get; set; }

    public ProbeParent? Parent { get; set; }
}

public class ProbeDbContext(DbContextOptions<ProbeDbContext> options) : DbContext(options)
{
    public DbSet<ProbeParent> Parents => Set<ProbeParent>();

    public DbSet<ProbeChild> Children => Set<ProbeChild>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<ProbeParent>(b =>
        {
            b.Property(x => x.Name).HasMaxLength(64).IsRequired();
            b.Property(x => x.Bio).HasMaxLength(128);
        });
        modelBuilder.Entity<ProbeChild>(b => b.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId));
    }
}

/// <summary>
/// 【特征化】建表 SQL 生成路径 + 整库创建状态判定（为“建表时内联 FK”改造提供基线）。
/// 结论（实测）：
/// ① 反射桥产出的 <c>GenerateCreateScript</c> 带上模型 facets（长度/可空/主键/自增），且**无导航列、无残留占位符**（已修复）。
/// ② 真正建表（<c>InitTables</c>）产出的 DDL 是**正确的**（无导航列、含 FK）。
/// ③ 创建状态（完全对齐 EF）：库不存在→true；库存在且有表→false（不动作）；**部分存在**（删一张表）→ false 且**不补建**。
/// </summary>
public class SqlSugarCreatePathCharacterizationTests
{
    [Fact]
    public void 建表SQL路径_带facets无导航列无占位符_且部分存在不补建()
    {
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(Path.GetTempPath(), $"wta-createpath-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ProbeDbContext>().UseSqlSugar($"Data Source={path}").Options;
        try
        {
            string script;
            using (var context = new ProbeDbContext(options))
            {
                script = context.Database.GenerateCreateScript();
            }

            // ① 反射路径带上了 facets（长度/可空）
            Assert.Contains("varchar(64)", script);
            Assert.Contains("varchar(128)", script);
            // ① 已修：不再产生导航列、不残留 $PrimaryKey 占位符
            Assert.DoesNotContain("$PrimaryKey", script);
            Assert.DoesNotContain("\"Parent\"", script);

            bool fresh;
            using (var context = new ProbeDbContext(options))
            {
                fresh = context.Database.EnsureCreated();
            }
            Assert.True(fresh);

            // ② 真正建表：父表无导航列；子表含 FK
            var parentDdl = QueryScalar(path, "SELECT sql FROM sqlite_master WHERE name='probe_parent'") ?? string.Empty;
            var childDdl = QueryScalar(path, "SELECT sql FROM sqlite_master WHERE name='probe_child'") ?? string.Empty;
            Assert.DoesNotContain("\"Parent\"", parentDdl);
            Assert.Contains("varchar(64)", parentDdl);
            Assert.Contains("FOREIGN KEY", childDdl);

            using (var context = new ProbeDbContext(options))
            {
                Assert.False(context.Database.EnsureCreated());
            }

            // ③ 部分存在（删一张表）：库已有表 → 视为已完成 → 返回 false，且**不补建**（完全对齐 EF）
            Exec(path, "DROP TABLE probe_child");
            bool partial;
            using (var context = new ProbeDbContext(options))
            {
                partial = context.Database.EnsureCreated();
            }
            Assert.False(partial);
            Assert.True(string.IsNullOrEmpty(QueryScalar(path, "SELECT name FROM sqlite_master WHERE name='probe_child'")));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static string? QueryScalar(string path, string sql)
    {
        using var client = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path}", DbType = DbType.Sqlite, IsAutoCloseConnection = true });
        return client.Ado.GetString(sql);
    }

    private static void Exec(string path, string sql)
    {
        using var client = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path}", DbType = DbType.Sqlite, IsAutoCloseConnection = true });
        client.Ado.ExecuteCommand(sql);
    }
}
