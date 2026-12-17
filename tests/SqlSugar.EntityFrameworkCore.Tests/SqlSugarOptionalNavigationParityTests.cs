using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>可选引用导航在**中间**的模型：<c>Parent.OptItem</c>（可空外键）→ <c>OptItem.SubItems</c>（集合）。</summary>
[Table("opt_parents")]
public class OptParent
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public int? OptItemId { get; set; }

    public OptItem? OptItem { get; set; }
}

[Table("opt_items")]
public class OptItem
{
    public int Id { get; set; }

    public string Label { get; set; } = string.Empty;

    public List<OptSubItem> SubItems { get; set; } = [];
}

[Table("opt_sub_items")]
public class OptSubItem
{
    public int Id { get; set; }

    public int ItemId { get; set; }
}

public class OptionalNavDbContext(DbContextOptions<OptionalNavDbContext> options) : DbContext(options)
{
    public DbSet<OptParent> Parents => Set<OptParent>();

    public DbSet<OptItem> Items => Set<OptItem>();

    public DbSet<OptSubItem> SubItems => Set<OptSubItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OptParent>()
            .HasOne(parent => parent.OptItem)
            .WithMany()
            .HasForeignKey(parent => parent.OptItemId)
            .IsRequired(false);

        modelBuilder.Entity<OptItem>()
            .HasMany(item => item.SubItems)
            .WithOne()
            .HasForeignKey(subItem => subItem.ItemId);
    }
}

/// <summary>
/// <c>SelectMany(p =&gt; p.OptItem.SubItems)</c>：中间是**可选**引用导航。对照 EF 官方 SQLite Provider 的结果。
/// </summary>
public class SqlSugarOptionalNavigationParityTests
{
    [Fact]
    public async Task 可选中间引用导航_展开_与EF一致()
    {
        using var database = new OptionalNavDatabase();

        var ef = await database.RunEf(context => context.Parents
            .SelectMany(parent => parent.OptItem!.SubItems)
            .Select(subItem => $"{subItem.Id}")
            .ToListAsync());

        var ours = await database.RunSugar(context => context.Parents
            .SelectMany(parent => parent.OptItem!.SubItems)
            .Select(subItem => $"{subItem.Id}")
            .ToListAsync());

        // 语义：p1→(跳过)；p2→两个子项；p3→中间为空
        Assert.Equal(ef.OrderBy(item => item).ToList(), ours.OrderBy(item => item).ToList());
    }

    [Fact]
    public async Task 可选中间引用导航_多跳展开_与EF一致()
    {
        using var database = new OptionalNavDatabase();

        var ef = await database.RunEf(context => context.Parents
            .SelectMany(parent => parent.OptItem!.SubItems)
            .Select(subItem => $"{subItem.Id}")
            .ToListAsync());

        Assert.Equal(["1", "2", "3"], ef.OrderBy(item => item));
    }

    private sealed class OptionalNavDatabase : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"wta-sugar-optnav-{Guid.NewGuid():N}.db");

        public OptionalNavDatabase()
        {
            SqliteConnection.ClearAllPools();

            using (var context = CreateSugarContext())
            {
                context.Database.EnsureCreated();
            }

            using var connection = new SqliteConnection($"Data Source={_path}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO opt_items (Id, Label) VALUES (10, 'a');
                INSERT INTO opt_items (Id, Label) VALUES (20, 'b');
                INSERT INTO opt_sub_items (Id, ItemId) VALUES (1, 10);
                INSERT INTO opt_sub_items (Id, ItemId) VALUES (2, 10);
                INSERT INTO opt_sub_items (Id, ItemId) VALUES (3, 20);
                INSERT INTO opt_parents (Id, Name, OptItemId) VALUES (1, 'p1', 10);
                INSERT INTO opt_parents (Id, Name, OptItemId) VALUES (2, 'p2', NULL);
                INSERT INTO opt_parents (Id, Name, OptItemId) VALUES (3, 'p3', 20);
                """;
            command.ExecuteNonQuery();
        }

        public OptionalNavDbContext CreateEfContext()
            => new(new DbContextOptionsBuilder<OptionalNavDbContext>().UseSqlite($"Data Source={_path}").Options);

        public OptionalNavDbContext CreateSugarContext()
            => new(new DbContextOptionsBuilder<OptionalNavDbContext>().UseSqlSugar($"Data Source={_path}").Options);

        public async Task<List<string>> RunEf(Func<OptionalNavDbContext, Task<List<string>>> shape)
        {
            await using var context = CreateEfContext();
            return await shape(context);
        }

        public async Task<List<string>> RunSugar(Func<OptionalNavDbContext, Task<List<string>>> shape)
        {
            await using var context = CreateSugarContext();
            return await shape(context);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(_path); } catch { }
        }
    }
}
