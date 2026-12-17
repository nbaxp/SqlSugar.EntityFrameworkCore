using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

// ===== JSON 列模型（EF：OwnsOne/OwnsMany + ToJson） =====

public class JsonBlog
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public JsonOwner Owner { get; set; } = new();

    public List<JsonItem> Items { get; set; } = [];
}

public class JsonOwner
{
    public string? Name { get; set; }

    public int Age { get; set; }
}

public class JsonItem
{
    public string? Title { get; set; }

    public decimal Price { get; set; }
}

public class JsonDbContext(DbContextOptions<JsonDbContext> options) : DbContext(options)
{
    public DbSet<JsonBlog> Blogs => Set<JsonBlog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<JsonBlog>().OwnsOne(blog => blog.Owner, owner => owner.ToJson());
        modelBuilder.Entity<JsonBlog>().OwnsMany(blog => blog.Items, item => item.ToJson());
    }
}

/// <summary>
/// JSON 列（EF 的 <c>OwnsOne</c>/<c>OwnsMany</c> + <c>ToJson</c>）：**不支持**。
/// 实测：SqlSugar 会把 owned 类型当**独立表**建（主表没有 JSON 列），读回默认值（**静默错误**）
/// → Provider 改为**明确报错**（不静默）。EFCore.Sqlite 支持（JSON 列为 TEXT，且可做 JSON 内查询）。
/// </summary>
public class SqlSugarJsonColumnTests
{
    [Fact]
    public async Task JSON列_明确报NotSupportedException()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-json-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<JsonDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;
        try
        {
            var exception = Assert.ThrowsAny<NotSupportedException>(() =>
            {
                using var context = new JsonDbContext(options);
                context.Database.EnsureCreated();
            });

            Assert.Contains("JSON", exception.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
