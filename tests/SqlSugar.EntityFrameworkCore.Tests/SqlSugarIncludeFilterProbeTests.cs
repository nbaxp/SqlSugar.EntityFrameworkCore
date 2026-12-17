using System.ComponentModel.DataAnnotations;

using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// Include 子实体的全局过滤器（软删 <c>!Deleted</c>）在 SQL Server 上必须合法——
/// Include 加载器会自己下发子实体过滤器，此前绕过了布尔谓词改写，SQL Server 报“无布尔类型”。
/// 需要环境变量 <c>WTA_PROBE_SQLSERVER</c>（无 Database 段）；默认跳过。
/// </summary>
public class SqlSugarIncludeFilterProbeTests
{
    [Fact]
    public async Task SQLServer_删父前置空直接子节点可用()
    {
        var baseConnection = Environment.GetEnvironmentVariable("WTA_PROBE_SQLSERVER");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            return;
        }

        var connection = $"{baseConnection.TrimEnd(';')};Database=WtaDelProbe_{Guid.NewGuid():N};";
        var options = new DbContextOptionsBuilder<IncDbContext>()
            .UseSqlSugar(connection, DbType.SqlServer)
            .Options;

        await using (var context = new IncDbContext(options))
        {
            context.Database.EnsureCreated();
            var parent = new IncParent { Name = "p" };
            context.Parents.Add(parent);
            await context.SaveChangesAsync();
            context.Children.Add(new IncChild { ParentId = parent.Id, Name = "c" });
            await context.SaveChangesAsync();
        }

        await using (var context = new IncDbContext(options))
        {
            // 镜像 GenericAppService.Delete：把直接子节点父置空（Modified）+ 删父（Deleted），同一次 SaveChanges
            var parent = await context.Parents.SingleAsync();
            var children = await context.Children.Where(child => child.ParentId == parent.Id).ToListAsync();
            foreach (var child in children)
            {
                child.ParentId = null;
            }

            context.Parents.Remove(parent);
            await context.SaveChangesAsync();
        }

        await using (var context = new IncDbContext(options))
        {
            Assert.Empty(await context.Parents.ToListAsync());
            var child = await context.Children.SingleAsync();
            Assert.Null(child.ParentId);
        }
    }

    [Fact]
    public async Task SQLServer_中文字符串往返不丢失()
    {
        var baseConnection = Environment.GetEnvironmentVariable("WTA_PROBE_SQLSERVER");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            return;
        }

        var connection = $"{baseConnection.TrimEnd(';')};Database=WtaUnicodeProbe_{Guid.NewGuid():N};";
        var options = new DbContextOptionsBuilder<IncDbContext>()
            .UseSqlSugar(connection, DbType.SqlServer)
            .Options;

        const string bounded = "中文名称-有长度";
        const string unlimited = "中文备注-不限长：一二三四五六七八九十";

        await using (var context = new IncDbContext(options))
        {
            context.Database.EnsureCreated();
            context.Parents.Add(new IncParent { Name = bounded, Memo = unlimited });
            await context.SaveChangesAsync();
        }

        using (var raw = new global::SqlSugar.SqlSugarClient(new global::SqlSugar.ConnectionConfig
        {
            ConnectionString = connection,
            DbType = global::SqlSugar.DbType.SqlServer,
            IsAutoCloseConnection = true,
        }))
        {
            var nameType = raw.Ado.GetString("SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='IncParent' AND COLUMN_NAME='Name'");
            var memoType = raw.Ado.GetString("SELECT DATA_TYPE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='IncParent' AND COLUMN_NAME='Memo'");
            Assert.Equal("nvarchar", nameType);
            Assert.Equal("nvarchar", memoType);
        }

        await using (var context = new IncDbContext(options))
        {
            var parent = await context.Parents.SingleAsync();
            Assert.Equal(bounded, parent.Name);
            Assert.Equal(unlimited, parent.Memo);
        }
    }

    [Fact]
    public async Task SQLServer_左连接内侧过滤器可用()
    {
        var baseConnection = Environment.GetEnvironmentVariable("WTA_PROBE_SQLSERVER");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            return;
        }

        var connection = $"{baseConnection.TrimEnd(';')};Database=WtaJoinFilterProbe_{Guid.NewGuid():N};";
        var options = new DbContextOptionsBuilder<IncDbContext>()
            .UseSqlSugar(connection, DbType.SqlServer)
            .Options;

        await using (var context = new IncDbContext(options))
        {
            context.Database.EnsureCreated();
            var parent = new IncParent { Name = "p" };
            context.Parents.Add(parent);
            await context.SaveChangesAsync();
            context.Children.Add(new IncChild { ParentId = parent.Id, Name = "c", Deleted = false });
            await context.SaveChangesAsync();
        }

        await using (var context = new IncDbContext(options))
        {
            // 镜像 MenuInfoAppService：LEFT JOIN，内侧带显式过滤 + 子表全局过滤器（!Deleted）
            var query = from parent in context.Parents.IgnoreQueryFilters().AsNoTracking()
                        join child in context.Children.AsNoTracking().Where(c => c.Name != "zzz")
                            on parent.Id equals child.ParentId into groupJoin
                        from child in groupJoin.DefaultIfEmpty()
                        select new
                        {
                            Parent = parent,
                            ChildName = child != null ? child.Name : null
                        };

            var list = await query.ToListAsync();
            var item = Assert.Single(list);
            Assert.Equal("c", item.ChildName);
        }
    }

    [Fact]
    public async Task SQLServer_左连接投影三元可用()
    {
        var baseConnection = Environment.GetEnvironmentVariable("WTA_PROBE_SQLSERVER");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            return;
        }

        var connection = $"{baseConnection.TrimEnd(';')};Database=WtaJoinProbe_{Guid.NewGuid():N};";
        var options = new DbContextOptionsBuilder<IncDbContext>()
            .UseSqlSugar(connection, DbType.SqlServer)
            .Options;

        await using (var context = new IncDbContext(options))
        {
            context.Database.EnsureCreated();
            var parent = new IncParent { Name = "p" };
            context.Parents.Add(parent);
            await context.SaveChangesAsync();
            context.Children.Add(new IncChild { ParentId = parent.Id, Name = "c", Deleted = false });
            await context.SaveChangesAsync();
        }

        await using (var context = new IncDbContext(options))
        {
            // 镜像 MenuInfoAppService：LEFT JOIN + DefaultIfEmpty + 投影里的三元
            var query = from child in context.Children.IgnoreQueryFilters().AsNoTracking()
                        join parent in context.Parents.AsNoTracking() on child.ParentId equals parent.Id into groupJoin
                        from parent in groupJoin.DefaultIfEmpty()
                        orderby child.Id
                        select new
                        {
                            Child = child,
                            ParentName = parent != null ? parent.Name : null
                        };

            var list = await query.ToListAsync();
            var item = Assert.Single(list);
            Assert.Equal("p", item.ParentName);
        }
    }

    [Fact]
    public async Task SQLServer_客户端列表Any内嵌Contains可用()
    {
        var baseConnection = Environment.GetEnvironmentVariable("WTA_PROBE_SQLSERVER");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            return;
        }

        var connection = $"{baseConnection.TrimEnd(';')};Database=WtaAnyProbe_{Guid.NewGuid():N};";
        var options = new DbContextOptionsBuilder<IncDbContext>()
            .UseSqlSugar(connection, DbType.SqlServer)
            .Options;

        await using (var context = new IncDbContext(options))
        {
            context.Database.EnsureCreated();
            var parent = new IncParent { Name = "p" };
            context.Parents.Add(parent);
            await context.SaveChangesAsync();
            context.Children.AddRange(
                new IncChild { ParentId = parent.Id, Name = "admin", Deleted = false },
                new IncChild { ParentId = parent.Id, Name = "guest", Deleted = false });
            await context.SaveChangesAsync();
        }

        var roles = new List<string> { "admin" };
        await using (var context = new IncDbContext(options))
        {
            var matched = await context.Children.IgnoreQueryFilters()
                .Where(child => roles.Any(role => child.Name.Contains(role)))
                .ToListAsync();
            Assert.Single(matched);
        }
    }

    [Fact]
    public async Task SQLServer_子查询内取反谓词可用()
    {
        var baseConnection = Environment.GetEnvironmentVariable("WTA_PROBE_SQLSERVER");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            return;
        }

        var connection = $"{baseConnection.TrimEnd(';')};Database=WtaSubProbe_{Guid.NewGuid():N};";
        var options = new DbContextOptionsBuilder<IncDbContext>()
            .UseSqlSugar(connection, DbType.SqlServer)
            .Options;

        await using (var context = new IncDbContext(options))
        {
            context.Database.EnsureCreated();
            var parent = new IncParent { Name = "p" };
            context.Parents.Add(parent);
            await context.SaveChangesAsync();
            context.Children.Add(new IncChild { ParentId = parent.Id, Name = "c", Deleted = false });
            await context.SaveChangesAsync();
        }

        await using (var context = new IncDbContext(options))
        {
            // 子查询内带取反谓词（!Deleted）+ 导航 SelectMany，主查询用 IN 包含它
            var ids = context.Parents.IgnoreQueryFilters()
                .SelectMany(parent => parent.Children)
                .IgnoreQueryFilters()
                .Where(child => !child.Deleted)
                .Select(child => child.Id);
            var parents = await context.Parents.Where(parent => ids.Contains(parent.Id)).ToListAsync();
            Assert.Single(parents);
        }
    }

    [Fact]
    public async Task Include子实体过滤器_SQLServer上不报错且过滤正确()
    {
        var baseConnection = Environment.GetEnvironmentVariable("WTA_PROBE_SQLSERVER");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            return;
        }

        var connection = $"{baseConnection.TrimEnd(';')};Database=WtaIncProbe_{Guid.NewGuid():N};";
        var options = new DbContextOptionsBuilder<IncDbContext>()
            .UseSqlSugar(connection, DbType.SqlServer)
            .Options;

        await using (var context = new IncDbContext(options))
        {
            context.Database.EnsureCreated();
            var parent = new IncParent { Name = "p" };
            context.Parents.Add(parent);
            await context.SaveChangesAsync();

            context.Children.AddRange(
                new IncChild { ParentId = parent.Id, Name = "alive", Deleted = false },
                new IncChild { ParentId = parent.Id, Name = "gone", Deleted = true });
            await context.SaveChangesAsync();
        }

        await using (var context = new IncDbContext(options))
        {
            var parents = await context.Parents.Include(parent => parent.Children).ToListAsync();

            var loaded = Assert.Single(parents);
            var child = Assert.Single(loaded.Children);
            Assert.Equal("alive", child.Name);
        }
    }
}

public class IncParent
{
    public int Id { get; set; }

    [MaxLength(64)]
    public string Name { get; set; } = string.Empty;

    /// <summary>不限长字符串（建表应为 nvarchar(max)）。</summary>
    public string? Memo { get; set; }

    public List<IncChild> Children { get; set; } = [];
}

public class IncChild
{
    public int Id { get; set; }

    public int? ParentId { get; set; }

    [MaxLength(64)]
    public string Name { get; set; } = string.Empty;

    public bool Deleted { get; set; }
}

public class IncDbContext(DbContextOptions<IncDbContext> options) : DbContext(options)
{
    public DbSet<IncParent> Parents => Set<IncParent>();

    public DbSet<IncChild> Children => Set<IncChild>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        _ = modelBuilder.Entity<IncParent>().HasMany(parent => parent.Children).WithOne().HasForeignKey(child => child.ParentId);
        _ = modelBuilder.Entity<IncChild>().HasQueryFilter(child => !child.Deleted);
    }
}
