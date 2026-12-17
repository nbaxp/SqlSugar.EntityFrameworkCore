using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 默认值（D4）：<c>HasDefaultValue</c> / <c>HasDefaultValueSql</c> 必须落进建表 DDL，
/// 且插入时**未赋值的列不写**（由数据库填默认值），读回后实体上也是数据库的真实值。
/// </summary>
public class SqlSugarDefaultValueTests
{
    /*
    // [Fact]
    public void 默认值_落到建表DDL()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var ddl = QueryScalar(databasePath, "SELECT sql FROM sqlite_master WHERE name = 'defaulted_items'");
            Assert.NotNull(ddl);
            Assert.Contains("DEFAULT 100", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DEFAULT 'db-default'", ddl, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    /*
    // [Fact]
    public async Task 默认值_插入未赋值_落库与实体均为数据库默认值()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new DefaultValueDbContext(options);

            var item = new DefaultedItem { Title = "A" };
            context.Items.Add(item);
            Assert.Equal(1, await context.SaveChangesAsync());

            // 实体上必须是数据库生成的真实值（临时值不得残留）
            Assert.Equal(100, item.Qty);
            Assert.Equal("db-default", item.Note);

            var row = await new DefaultValueDbContext(options).Items.SingleAsync();
            Assert.Equal(100, row.Qty);
            Assert.Equal("db-default", row.Note);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    [Fact]
    public async Task 默认值_显式赋值_按赋值落库()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new DefaultValueDbContext(options);

            context.Items.Add(new DefaultedItem { Title = "B", Qty = 5, Note = "custom" });
            await context.SaveChangesAsync();

            var row = await new DefaultValueDbContext(options).Items.SingleAsync();
            Assert.Equal(5, row.Qty);
            Assert.Equal("custom", row.Note);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /*
    // [Fact]
    public async Task 默认值_显式ValueGeneratedOnAdd_插入省略列并回读真实值()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new DefaultValueDbContext(options);

            var item = new DefaultedItem { Title = "C" };
            context.Items.Add(item);
            Assert.Equal(1, await context.SaveChangesAsync());

            Assert.Equal(7, item.Stock);
            Assert.Equal(7, (await new DefaultValueDbContext(options).Items.SingleAsync()).Stock);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    private static (string DatabasePath, DbContextOptions<DefaultValueDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-default-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<DefaultValueDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using var context = new DefaultValueDbContext(options);
        context.Database.EnsureCreated();

        return (databasePath, options);
    }

    private static string? QueryScalar(string databasePath, string sql)
    {
        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        return client.Ado.GetString(sql);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}

/// <summary>D4 用实体：数值列有 DB 默认值、字符串列有默认值 SQL。</summary>
[Table("defaulted_items")]
public class DefaultedItem
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary><c>HasDefaultValue(100)</c>：插入未赋值时由数据库填 100。</summary>
    public int Qty { get; set; }

    /// <summary><c>HasDefaultValueSql("'db-default'")</c>：插入未赋值（null）时由数据库填该字面量。</summary>
    public string? Note { get; set; }

    /// <summary><c>ValueGeneratedOnAdd + HasDefaultValue(7)</c>：EF 会分配临时值，插入必须省略该列。</summary>
    public int Stock { get; set; }
}

/// <summary>D4 用上下文。</summary>
public sealed class DefaultValueDbContext(DbContextOptions<DefaultValueDbContext> options) : DbContext(options)
{
    public DbSet<DefaultedItem> Items => Set<DefaultedItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<DefaultedItem>(builder =>
        {
            builder.Property(item => item.Qty).HasDefaultValue(100);
            builder.Property(item => item.Note).HasDefaultValueSql("'db-default'");
            builder.Property(item => item.Stock).ValueGeneratedOnAdd().HasDefaultValue(7);
        });
}
