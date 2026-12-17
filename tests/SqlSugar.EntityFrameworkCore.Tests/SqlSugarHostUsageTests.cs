using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 宿主（wta9 backend）真实用法的等价模型：Guid 主键（ValueGeneratedNever）、
/// 枚举存字符串、DateTime 双向转 UTC、具名全局过滤器（软删 + 租户）、
/// <c>Version</c> 乐观锁、自引用树、<c>(TenantId, Number)</c> 唯一索引。
/// 这些约定与 <c>Wta.Shared.Infrastructure</c> 的 <c>ModelBuilderEntityConfigurationExtensions</c> 一致，
/// 用来在库内拦住“只在本库简陋模型上通过、一到宿主就崩”的问题。
/// </summary>
public class SqlSugarHostUsageTests
{
    [Fact]
    public async Task 插入_GuidEmpty主键按原值写入_枚举存字符串_时间存UTC()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var created = new DateTime(2026, 1, 2, 8, 0, 0, DateTimeKind.Local);
            await using (var context = new HostLikeDbContext(options))
            {
                context.TenantId = TenantA;
                context.Documents.Add(new HostLikeDocument
                {
                    Id = Guid.Empty,
                    Number = "D-001",
                    Name = "文档",
                    Status = DocumentStatus.Published,
                    CreatedAt = created,
                    TenantId = TenantA
                });

                Assert.Equal(1, await context.SaveChangesAsync());
            }

            Assert.Equal(Guid.Empty.ToString(), QueryScalar(databasePath, "SELECT Id FROM host_like_documents LIMIT 1"));
            Assert.Equal("Published", QueryScalar(databasePath, "SELECT Status FROM host_like_documents LIMIT 1"));
            Assert.Equal(created.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss"), QueryScalar(databasePath, "SELECT CreatedAt FROM host_like_documents LIMIT 1"));

            await using (var verify = new HostLikeDbContext(options))
            {
                verify.TenantId = TenantA;
                var stored = await verify.Documents.SingleAsync();
                Assert.Equal(Guid.Empty, stored.Id);
                Assert.Equal(DocumentStatus.Published, stored.Status);
                Assert.Equal(DateTimeKind.Utc, stored.CreatedAt.Kind);
                Assert.Equal(created.ToUniversalTime(), stored.CreatedAt);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /*
    // [Fact]
    public async Task 归档_软删与并发令牌同行更新_落库为UTC()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var id = await SeedAsync(options, "D-101", "待归档");
            var archivedAt = new DateTime(2026, 3, 4, 9, 30, 0, DateTimeKind.Local);

            await using (var context = new HostLikeDbContext(options))
            {
                context.TenantId = TenantA;
                var document = await context.Documents.SingleAsync(item => item.Id == id);
                document.IsDeleted = true;
                document.Version += 1;
                document.UpdatedAt = archivedAt;

                Assert.Equal(1, await context.SaveChangesAsync());
            }

            // 宿主 Archive：IsDeleted + Version（普通列，一条实体 UPDATE）+ UpdatedAt（转换列，一条表达式 UPDATE）
            Assert.Equal("1", QueryScalar(databasePath, "SELECT IsDeleted FROM host_like_documents LIMIT 1"));
            Assert.Equal("1", QueryScalar(databasePath, "SELECT Version FROM host_like_documents LIMIT 1"));
            Assert.Equal(
                archivedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                QueryScalar(databasePath, "SELECT UpdatedAt FROM host_like_documents LIMIT 1"));

            // 可空转换列必须同样回落为 UTC（ProviderClrType 是 DateTime?，装箱值 DateTime 会被类型检查挡掉）。
            await using (var verify = new HostLikeDbContext(options))
            {
                verify.TenantId = TenantA;
                var stored = await verify.Documents.IgnoreQueryFilters().SingleAsync(item => item.Id == id);
                Assert.Equal(DateTimeKind.Utc, stored.UpdatedAt?.Kind);
                Assert.Equal(archivedAt.ToUniversalTime(), stored.UpdatedAt);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    [Fact]
    public async Task 并发冲突_令牌被他人改动_抛DbUpdateConcurrencyException()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var id = await SeedAsync(options, "D-201", "并发");

            await using (var context = new HostLikeDbContext(options))
            {
                context.TenantId = TenantA;
                var document = await context.Documents.SingleAsync(item => item.Id == id);
                document.Name = "我的修改";
                document.UpdatedAt = DateTime.UtcNow;

                // 另一个连接在“我”提交前把令牌改掉。
                await BumpVersionAsync(databasePath, id);

                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => context.SaveChangesAsync());
            }

            Assert.Equal("1", QueryScalar(databasePath, "SELECT Version FROM host_like_documents LIMIT 1"));
            Assert.Equal("并发", QueryScalar(databasePath, "SELECT Name FROM host_like_documents LIMIT 1"));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 查询_软删与租户过滤器默认生效_IgnoreQueryFilters取回全部()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await SeedAsync(options, "D-301", "A-有效");
            await SeedAsync(options, "D-302", "A-已删", isDeleted: true);
            await SeedAsync(options, "D-401", "B-有效", tenantId: TenantB);

            await using (var context = new HostLikeDbContext(options))
            {
                context.TenantId = TenantA;
                Assert.Equal(["A-有效"], await context.Documents.Select(item => item.Name).ToListAsync());
            }

            // 闸门：显式忽略过滤器后必须能看到全部三行（证明上面的“只剩一行”来自过滤器而非数据缺失）。
            await using (var context = new HostLikeDbContext(options))
            {
                context.TenantId = TenantA;
                var all = await context.Documents.IgnoreQueryFilters().Select(item => item.Name).ToListAsync();
                Assert.Equal(3, all.Count);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 树形_自引用_Include子节点()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            Guid rootId;
            await using (var context = new HostLikeDbContext(options))
            {
                context.TenantId = TenantA;
                var root = new HostLikeDocument
                {
                    Id = Guid.NewGuid(),
                    Number = "T-1",
                    Name = "根",
                    CreatedAt = DateTime.UtcNow,
                    TenantId = TenantA
                };
                var child = new HostLikeDocument
                {
                    Id = Guid.NewGuid(),
                    Number = "T-1-1",
                    Name = "子",
                    CreatedAt = DateTime.UtcNow,
                    TenantId = TenantA,
                    Parent = root
                };
                context.Documents.AddRange(root, child);
                await context.SaveChangesAsync();
                rootId = root.Id;
            }

            await using (var verify = new HostLikeDbContext(options))
            {
                verify.TenantId = TenantA;
                var loaded = await verify.Documents.Include(item => item.Children).SingleAsync(item => item.Id == rootId);
                Assert.Equal(["子"], loaded.Children.Select(item => item.Name));
            }

            await using (var verify = new HostLikeDbContext(options))
            {
                verify.TenantId = TenantA;
                var child = await verify.Documents.SingleAsync(item => item.Number == "T-1-1");
                Assert.Equal(rootId, child.ParentId);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /*
    // [Fact]
    public async Task 唯一索引_同租户重号_抛DbUpdateException()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await SeedAsync(options, "D-501", "第一条");

            await using (var context = new HostLikeDbContext(options))
            {
                context.TenantId = TenantA;
                context.Documents.Add(new HostLikeDocument
                {
                    Id = Guid.NewGuid(),
                    Number = "D-501",
                    Name = "重号",
                    CreatedAt = DateTime.UtcNow,
                    TenantId = TenantA
                });

                await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    */

    [Fact]
    public async Task 列表页_过滤排序分页投影与计数()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            foreach (var (number, name) in new[] { ("D-601", "甲"), ("D-602", "乙"), ("D-603", "丙"), ("D-604", "丁"), ("D-605", "戊") })
            {
                await SeedAsync(options, number, name);
            }

            await using (var context = new HostLikeDbContext(options))
            {
                context.TenantId = TenantA;
                var page = await context.Documents
                    .Where(item => item.Number.StartsWith("D-6"))
                    .OrderByDescending(item => item.Number)
                    .Skip(1)
                    .Take(2)
                    .Select(item => new { item.Number, item.Name })
                    .ToListAsync();

                Assert.Equal(["D-604", "D-603"], page.Select(item => item.Number));

                var total = await context.Documents.CountAsync(item => item.Number.StartsWith("D-6"));
                Assert.Equal(5, total);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private async Task<Guid> SeedAsync(
        DbContextOptions<HostLikeDbContext> options,
        string number,
        string name,
        bool isDeleted = false,
        Guid? tenantId = null)
    {
        await using var context = new HostLikeDbContext(options);
        context.TenantId = tenantId ?? TenantA;
        var document = new HostLikeDocument
        {
            Id = Guid.NewGuid(),
            Number = number,
            Name = name,
            Status = DocumentStatus.Draft,
            CreatedAt = DateTime.UtcNow,
            IsDeleted = isDeleted,
            TenantId = context.TenantId
        };
        context.Documents.Add(document);
        await context.SaveChangesAsync();
        return document.Id;
    }

    private static Task BumpVersionAsync(string databasePath, Guid id)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE host_like_documents SET Version = Version + 1 WHERE Id = $id";
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery();
        SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    }

    private static string? QueryScalar(string databasePath, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={databasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToString(value);
    }

    private static (string DatabasePath, DbContextOptions<HostLikeDbContext> Options) CreateDatabase()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"host-usage-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<HostLikeDbContext>()
            .UseSqlSugar($"Data Source={databasePath};Foreign Keys=True")
            .Options;

        using var context = new HostLikeDbContext(options);
        context.Database.EnsureCreated();
        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}

/// <summary>宿主用法里的枚举（落库为字符串）。</summary>
public enum DocumentStatus
{
    Draft = 0,
    Published = 1,
    Archived = 2
}

/// <summary>
/// 等价宿主 <c>BaseEntity + ITenantEntity + IVersionEntity + 软删 + 树形</c> 的实体。
/// 注意：可空时间列不给初值，避免 SqlSugar“DBNull 不赋值”语义掩盖 NULL（见 README 已知限制 #21）。
/// </summary>
public class HostLikeDocument
{
    public Guid Id { get; set; }
    public string Number { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DocumentStatus Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public bool IsDeleted { get; set; }
    public Guid TenantId { get; set; }
    public int Version { get; set; }
    public Guid? ParentId { get; set; }
    public HostLikeDocument? Parent { get; set; }
    public List<HostLikeDocument> Children { get; set; } = [];
}

/// <summary>按宿主 <c>BaseDbContext</c> 的全局约定建模（具名过滤器、枚举字符串、UTC、乐观锁、唯一索引、自引用）。</summary>
public sealed class HostLikeDbContext(DbContextOptions<HostLikeDbContext> options) : DbContext(options)
{
    private static readonly ValueConverter<DateTime, DateTime> UtcConverter = new(
        value => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime(),
        value => DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static readonly ValueConverter<DateTime?, DateTime?> NullableUtcConverter = new(
        value => value.HasValue ? (value.Value.Kind == DateTimeKind.Utc ? value : value.Value.ToUniversalTime()) : value,
        value => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : value);

    public Guid TenantId { get; set; }

    public DbSet<HostLikeDocument> Documents => Set<HostLikeDocument>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var builder = modelBuilder.Entity<HostLikeDocument>();
        builder.ToTable("host_like_documents");
        builder.HasKey(document => document.Id);
        builder.Property(document => document.Id).ValueGeneratedNever();
        builder.Property(document => document.Version).IsConcurrencyToken().ValueGeneratedNever();
        builder.Property(document => document.Name).IsRequired();
        builder.Property(document => document.Number).IsRequired();
        builder.HasIndex(document => new { document.TenantId, document.Number }).IsUnique();
        builder.Property(document => document.Status).HasConversion<string>();
        builder.Property(document => document.CreatedAt).HasConversion(UtcConverter);
        builder.Property(document => document.UpdatedAt).HasConversion(NullableUtcConverter);
        ConfigureTree(builder);

        // 与宿主一致的具名过滤器：软删 + 租户。
        builder.HasQueryFilter("IsDeleted", document => !((HostLikeDocument)document).IsDeleted);
        builder.HasQueryFilter("TenantId", document => ((HostLikeDocument)document).TenantId == TenantId);
    }

    private static void ConfigureTree(EntityTypeBuilder<HostLikeDocument> builder)
        => builder.HasOne(document => document.Parent)
            .WithMany(document => document.Children)
            .HasForeignKey(document => document.ParentId)
            .OnDelete(DeleteBehavior.ClientSetNull);
}
