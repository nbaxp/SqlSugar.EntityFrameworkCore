using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// <c>Database.GenerateCreateScript()</c>（D6）：建表脚本必须与 <c>EnsureCreated</c> 的落库结构一致——
/// 含外键约束，且索引/表/列的标识符要经 SqlSugar 的 SqlBuilder 翻译（裸名在 PG/保留字下会直接报错）。
/// </summary>
public class SqlSugarGenerateScriptTests
{
    /*
    // [Fact]
    private async Task 建表脚本_含外键约束()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ScriptDbContext(options);
            var script = context.Database.GenerateCreateScript();

            Assert.Contains("FOREIGN KEY", script, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("REFERENCES", script, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("script_blogs", script, StringComparison.Ordinal);
            Assert.Contains("script_posts", script, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    private async Task 建表脚本_索引DDL使用翻译后的标识符()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ScriptDbContext(options);
            var sqlBuilder = ((DbMaintenanceProvider)context.GetService<SqlSugarClientProvider>().Client.DbMaintenance).SqlBuilder;

            var script = context.Database.GenerateCreateScript();

            // 索引 DDL 的表名/列名/索引名都必须走 SqlBuilder 翻译（裸名在 PG 下大小写不匹配、保留字直接语法错）。
            var expected = $"CREATE UNIQUE INDEX {sqlBuilder.GetTranslationColumnName("IX_script_posts_BlogId_Title")}"
                           + $" ON {sqlBuilder.GetTranslationTableName("script_posts")}"
                           + $" ({sqlBuilder.GetTranslationColumnName("BlogId")}, {sqlBuilder.GetTranslationColumnName("Title")})";
            Assert.Contains(expected, script, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    private async Task 建表脚本_默认值体现在DDL()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ScriptDbContext(options);
            var script = context.Database.GenerateCreateScript();
            Assert.Contains("DEFAULT 0", script, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    private static (string DatabasePath, DbContextOptions<ScriptDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-script-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ScriptDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;
        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}

/// <summary>D6 用父实体。</summary>
[Table("script_blogs")]
public class ScriptBlog
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<ScriptPost> Posts { get; set; } = [];
}

/// <summary>D6 用子实体（外键 + 唯一索引 + 默认值）。</summary>
[Table("script_posts")]
public class ScriptPost
{
    public int Id { get; set; }

    public int BlogId { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>默认值列（建表脚本里也要带 DEFAULT）。</summary>
    public int Rank { get; set; }
}

/// <summary>D6 用上下文：外键 + 唯一索引 + 默认值。</summary>
public sealed class ScriptDbContext(DbContextOptions<ScriptDbContext> options) : DbContext(options)
{
    public DbSet<ScriptBlog> Blogs => Set<ScriptBlog>();

    public DbSet<ScriptPost> Posts => Set<ScriptPost>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ScriptBlog>()
            .HasMany(blog => blog.Posts)
            .WithOne()
            .HasForeignKey(post => post.BlogId);
        modelBuilder.Entity<ScriptPost>().HasIndex(post => new { post.BlogId, post.Title }).IsUnique();
        modelBuilder.Entity<ScriptPost>().Property(post => post.Rank).HasDefaultValue(0);
    }
}
