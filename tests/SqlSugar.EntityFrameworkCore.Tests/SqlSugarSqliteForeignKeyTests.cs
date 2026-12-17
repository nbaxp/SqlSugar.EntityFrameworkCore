using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

[Table("fk_parent")]
public class FkParent
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

[Table("fk_child")]
public class FkChild
{
    public int Id { get; set; }

    public int ParentId { get; set; }

    public FkParent? Parent { get; set; }
}

[Table("fk_comp_parent")]
public class FkCompositeParent
{
    public int A { get; set; }

    public int B { get; set; }

    public string Name { get; set; } = string.Empty;
}

[Table("fk_comp_child")]
public class FkCompositeChild
{
    public int Id { get; set; }

    public int A { get; set; }

    public int B { get; set; }

    public FkCompositeParent? Parent { get; set; }
}

public class FkDbContext(DbContextOptions<FkDbContext> options) : DbContext(options)
{
    public DbSet<FkParent> Parents => Set<FkParent>();

    public DbSet<FkChild> Children => Set<FkChild>();

    public DbSet<FkCompositeParent> CompositeParents => Set<FkCompositeParent>();

    public DbSet<FkCompositeChild> CompositeChildren => Set<FkCompositeChild>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<FkChild>(b => b.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Cascade));
        modelBuilder.Entity<FkCompositeParent>(b => b.HasKey(x => new { x.A, x.B }));
        modelBuilder.Entity<FkCompositeChild>(b =>
            b.HasOne(x => x.Parent).WithMany().HasForeignKey(x => new { x.A, x.B }).OnDelete(DeleteBehavior.Cascade));
    }
}

/// <summary>
/// SQLite 内联外键：DDL 落库 / 实际生效（违规插入失败）/ DB 级联删除 / 复合外键 / 二次 EnsureCreated 不破坏已有表。
/// </summary>
public class SqlSugarSqliteForeignKeyTests
{
    [Fact]
    public void SQLite外键_落库_生效_级联_复合_二建不破坏()
    {
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(Path.GetTempPath(), $"wta-sugar-fk-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<FkDbContext>().UseSqlSugar($"Data Source={path}").Options;
        try
        {
            using (var context = new FkDbContext(options))
            {
                Assert.True(context.Database.EnsureCreated());
            }

            using var client = new SqlSugarClient(new ConnectionConfig { ConnectionString = $"Data Source={path};Foreign Keys=True", DbType = DbType.Sqlite, IsAutoCloseConnection = true });

            // ① FK 落库（DDL + PRAGMA）
            Assert.Contains("FOREIGN KEY", client.Ado.GetString("SELECT sql FROM sqlite_master WHERE name='fk_child'")!);
            Assert.Contains("CASCADE", client.Ado.GetString("SELECT sql FROM sqlite_master WHERE name='fk_child'")!);
            Assert.Contains("FOREIGN KEY", client.Ado.GetString("SELECT sql FROM sqlite_master WHERE name='fk_comp_child'")!);
            Assert.Equal(1, client.Ado.GetInt("SELECT COUNT(*) FROM pragma_foreign_key_list('fk_child')"));
            Assert.Equal(2, client.Ado.GetInt("SELECT COUNT(*) FROM pragma_foreign_key_list('fk_comp_child')"));

            // ② 违规插入失败（FK 真的生效——需连接开启外键）
            client.Ado.ExecuteCommand("INSERT INTO fk_parent(Id,Name) VALUES(1,'p1')");
            Assert.ThrowsAny<Exception>(() => client.Ado.ExecuteCommand("INSERT INTO fk_child(Id,ParentId) VALUES(1,999)"));

            // ③ DB 级联删除：删父 → 子被级联删
            client.Ado.ExecuteCommand("INSERT INTO fk_child(Id,ParentId) VALUES(2,1)");
            Assert.Equal(1, client.Ado.GetInt("SELECT COUNT(*) FROM fk_child"));
            client.Ado.ExecuteCommand("DELETE FROM fk_parent WHERE Id=1");
            Assert.Equal(0, client.Ado.GetInt("SELECT COUNT(*) FROM fk_child"));

            // ④ 复合外键生效
            client.Ado.ExecuteCommand("INSERT INTO fk_comp_parent(A,B,Name) VALUES(1,2,'p')");
            Assert.ThrowsAny<Exception>(() => client.Ado.ExecuteCommand("INSERT INTO fk_comp_child(Id,A,B) VALUES(1,9,9)"));

            // ⑤ 二次 EnsureCreated：返回 false，且不重建/不改结构、不丢数据
            var ddlBefore = client.Ado.GetString("SELECT sql FROM sqlite_master WHERE name='fk_parent'");
            client.Ado.ExecuteCommand("INSERT INTO fk_parent(Id,Name) VALUES(7,'keep')");
            using (var context = new FkDbContext(options))
            {
                Assert.False(context.Database.EnsureCreated());
            }
            Assert.Equal(ddlBefore, client.Ado.GetString("SELECT sql FROM sqlite_master WHERE name='fk_parent'"));
            Assert.Equal(1, client.Ado.GetInt("SELECT COUNT(*) FROM fk_parent WHERE Id=7"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}
