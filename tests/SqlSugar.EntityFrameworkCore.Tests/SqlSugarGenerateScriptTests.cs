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
    [Fact]
    public async Task 建表脚本_含外键约束()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ScriptDbContext(options);
            var script = context.Database.GenerateCreateScript();

            // 执行脚本后查 PRAGMA，确认外键确实挂在 script_posts.BlogId → script_blogs.Id。
            using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                connection.Open();
                using (var create = connection.CreateCommand())
                {
                    create.CommandText = script;
                    create.ExecuteNonQuery();
                }

                using var pragma = connection.CreateCommand();
                pragma.CommandText = "PRAGMA foreign_key_list('script_posts')";
                using var reader = pragma.ExecuteReader();
                var found = false;
                while (reader.Read())
                {
                    if (reader.GetString(reader.GetOrdinal("table")) == "script_blogs"
                        && reader.GetString(reader.GetOrdinal("from")) == "BlogId"
                        && reader.GetString(reader.GetOrdinal("to")) == "Id")
                    {
                        found = true;
                    }
                }

                Assert.True(found, "脚本生成的外键应为 script_posts.BlogId → script_blogs.Id");
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 建表脚本_索引DDL使用翻译后的标识符()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ScriptDbContext(options);
            var script = context.Database.GenerateCreateScript();

            // SQLite 下 SqlBuilder 用反引号翻译标识符；写死期望串，避免用同一 sqlBuilder 自证。
            const string expected = "CREATE UNIQUE INDEX `IX_script_posts_BlogId_Title` ON `script_posts` (`BlogId`, `Title`)";
            Assert.Contains(expected, script, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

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

/// <summary>D6 用子实体（外键 + 唯一索引）。</summary>
[Table("script_posts")]
public class ScriptPost
{
    public int Id { get; set; }

    public int BlogId { get; set; }

    public string Title { get; set; } = string.Empty;

    public int Rank { get; set; }
}

/// <summary>D6 用上下文：外键 + 唯一索引。</summary>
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
