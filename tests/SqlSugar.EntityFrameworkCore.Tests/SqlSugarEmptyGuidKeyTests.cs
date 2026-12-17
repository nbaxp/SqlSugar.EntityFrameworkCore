using System.ComponentModel.DataAnnotations.Schema;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 以 <see cref="Guid.Empty" /> 作主键的实体（对应 backend 的 host 租户：
/// `PlatformDbSeeder` 明确 `Id = Guid.Empty`，模型里 `Property(Id).ValueGeneratedNever()`）。
/// 回归背景：SqlSugar 的 <c>Insertable</c> 会把空 Guid 主键自动改写成 <c>Guid.NewGuid()</c>，
/// 使 host 租户 ID 与 Iot 数据里的 `TenantId = Guid.Empty` 对不上（实测：启动时报“租户不存在”）。
/// EF（含 EFCore.Sqlite）的语义是按原值写入。
/// </summary>
[Table("egk_tenants")]
public class HostTenant
{
    public Guid Id { get; set; }

    public string Number { get; set; } = string.Empty;
}

public class EmptyGuidKeyDbContext(DbContextOptions<EmptyGuidKeyDbContext> options) : DbContext(options)
{
    public DbSet<HostTenant> Tenants => Set<HostTenant>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<HostTenant>().Property(tenant => tenant.Id).ValueGeneratedNever();
}

/// <summary>空 Guid 主键必须按原值写入（不被 SqlSugar 改写成随机 Guid）。</summary>
public class SqlSugarEmptyGuidKeyTests
{
    [Fact]
    public async Task 空Guid主键_按原值写入且不被改写()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using (var context = new EmptyGuidKeyDbContext(options))
            {
                context.Tenants.Add(new HostTenant { Id = Guid.Empty, Number = "host" });
                Assert.Equal(1, await context.SaveChangesAsync());
                Assert.Equal(Guid.Empty, context.Tenants.Local.Single().Id);
            }

            Assert.Equal("00000000-0000-0000-0000-000000000000", QueryScalar(databasePath, "SELECT Id FROM egk_tenants"));
            Assert.Equal("1", QueryScalar(databasePath, "SELECT COUNT(*) FROM egk_tenants"));
            Assert.Equal("host", QueryScalar(databasePath, "SELECT Number FROM egk_tenants"));

            // 也能按 Guid.Empty 查回来
            await using (var context = new EmptyGuidKeyDbContext(options))
            {
                var tenant = await context.Tenants.SingleAsync(item => item.Id == Guid.Empty);
                Assert.Equal("host", tenant.Number);
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<EmptyGuidKeyDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-emptyguid-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<EmptyGuidKeyDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new EmptyGuidKeyDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        return (databasePath, options);
    }

    private static string? QueryScalar(string databasePath, string sql)
    {
        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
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
