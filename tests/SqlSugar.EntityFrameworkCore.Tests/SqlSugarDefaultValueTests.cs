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
    [Fact]
    public void 默认值_落到建表DDL()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var ddl = QueryScalar(databasePath, "SELECT sql FROM sqlite_master WHERE name = 'defaulted_items'");
            Assert.NotNull(ddl);
            Assert.Contains("DEFAULT 100", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DEFAULT 'db-default'", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DEFAULT 1.5", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DEFAULT 'X'", ddl, StringComparison.OrdinalIgnoreCase);
            // 类型自身的括号完整保留，且 DEFAULT 跟在类型之后（不切进括号中间）。
            Assert.Contains("decimal(18,2)", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("varchar(50)", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("decimal(18,2) NOT NULL DEFAULT 1.5", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("varchar(50) NULL DEFAULT 'X'", ddl, StringComparison.OrdinalIgnoreCase);
            // DEFAULT 必须插在类型括号之后，不能切进 numeric(18,2) / varchar(50) 中间。
            Assert.DoesNotContain("numeric(18 DEFAULT", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("varchar(50 DEFAULT", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("(18 DEFAULT 1.5,2)", ddl, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("(50 DEFAULT 'X')", ddl, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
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

    [Fact]
    public async Task 默认值_回读后再保存_不产生UPDATE且值不变()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new DefaultValueDbContext(options);

            var item = new DefaultedItem { Title = "A" };
            context.Items.Add(item);
            Assert.Equal(1, await context.SaveChangesAsync());
            Assert.Equal(100, item.Qty);
            Assert.Equal("db-default", item.Note);

            // 回读写回后必须同步 Current/Original 并清临时标记：
            // 实体保持 Unchanged，再次 SaveChanges 不产生 UPDATE（affected=0）。
            Assert.All(context.ChangeTracker.Entries(), entry => Assert.Equal(EntityState.Unchanged, entry.State));
            Assert.Equal(0, await context.SaveChangesAsync());
            Assert.Equal(100, item.Qty);
            Assert.Equal("db-default", item.Note);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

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

    [Fact]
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

    /// <summary>带精度的 decimal：验证 DEFAULT 不被插进 numeric(18,2) 的类型括号中间。</summary>
    public decimal Amount { get; set; }

    /// <summary>带长度的 string：验证 DEFAULT 不被插进 varchar(50) 的类型括号中间。</summary>
    public string? Code { get; set; }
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
            builder.Property(item => item.Amount).HasPrecision(18, 2).HasDefaultValue(1.5m);
            builder.Property(item => item.Code).HasMaxLength(50).HasDefaultValue("X");
        });
}
