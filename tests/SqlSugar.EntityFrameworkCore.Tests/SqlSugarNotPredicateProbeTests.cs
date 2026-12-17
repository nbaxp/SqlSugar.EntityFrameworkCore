using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;
using SqlSugar.EntityFrameworkCore.Query.Internal;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 取反布尔谓词必须改写成“成员 = false”，而不是 <c>NOT 成员</c>。
/// 背景：SQL Server 没有布尔类型，<c>NOT &lt;bit 列&gt;</c> 非法（软删过滤器 <c>!o.IsDeleted</c> 正好命中）；
/// SQLite/MySQL/PostgreSQL 允许 <c>NOT 列</c>，所以只在 SQL Server 上炸。
/// </summary>
public class SqlSugarNotPredicateProbeTests
{
    /// <summary>
    /// SQL Server 上真实跑“裸布尔成员谓词 + 取反谓词”：<c>WHERE [Flag]</c> / <c>NOT [Flag]</c> 在 SQL Server 非法。
    /// 需要环境变量 <c>WTA_PROBE_SQLSERVER</c>（无 Database 段的连接串）；默认跳过。
    /// </summary>
    [Fact]
    public async Task SQLServer_裸布尔谓词与取反谓词均可用()
    {
        var baseConnection = Environment.GetEnvironmentVariable("WTA_PROBE_SQLSERVER");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            return;
        }

        var connection = $"{baseConnection.TrimEnd(';')};Database=WtaBoolProbe_{Guid.NewGuid():N};";
        var options = new DbContextOptionsBuilder<FlagDbContext>()
            .UseSqlSugar(connection, DbType.SqlServer)
            .Options;

        await using (var context = new FlagDbContext(options))
        {
            context.Database.EnsureCreated();
            context.Items.AddRange(
                new FlagItem { Name = "a", Flag = true },
                new FlagItem { Name = "b", Flag = false });
            await context.SaveChangesAsync();
        }

        await using (var context = new FlagDbContext(options))
        {
            var on = await context.Items.Where(item => item.Flag).ToListAsync();
            Assert.Single(on);
            Assert.Equal("a", on[0].Name);

            var off = await context.Items.Where(item => !item.Flag).ToListAsync();
            Assert.Single(off);
            Assert.Equal("b", off[0].Name);
        }
    }

    [Fact]
    public async Task SQLServer_三元布尔谓词可用()
    {
        var baseConnection = Environment.GetEnvironmentVariable("WTA_PROBE_SQLSERVER");
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            return;
        }

        var connection = $"{baseConnection.TrimEnd(';')};Database=WtaCondProbe_{Guid.NewGuid():N};";
        var options = new DbContextOptionsBuilder<FlagDbContext>()
            .UseSqlSugar(connection, DbType.SqlServer)
            .Options;

        await using (var context = new FlagDbContext(options))
        {
            context.Database.EnsureCreated();
            context.Items.AddRange(
                new FlagItem { Name = "a", Flag = true },
                new FlagItem { Name = "b", Flag = false },
                new FlagItem { Name = "c", Flag = false });
            await context.SaveChangesAsync();
        }

        var useFirst = true;
        await using (var context = new FlagDbContext(options))
        {
            var list = await context.Items
                .Where(item => useFirst ? (item.Name == "a" || item.Name == "b") : item.Name == "c")
                .ToListAsync();
            Assert.Equal(2, list.Count);
        }
    }

    [Fact]
    public void 裸布尔成员谓词被改写为等于_true()
    {
        var parameter = Expression.Parameter(typeof(FlagItem), "x");
        var member = Expression.Property(parameter, nameof(FlagItem.Flag));

        var rewritten = SqlSugarBooleanNotRewriter.Rewrite(member);

        var equal = Assert.IsAssignableFrom<BinaryExpression>(rewritten);
        Assert.Equal(ExpressionType.Equal, equal.NodeType);
        Assert.Same(member, equal.Left);
        Assert.True((bool)((ConstantExpression)equal.Right).Value!);
    }

    [Fact]
    public void 取反布尔成员被改写为等于_false()
    {
        var parameter = Expression.Parameter(typeof(FlagItem), "x");
        var member = Expression.Property(parameter, nameof(FlagItem.Flag));

        var rewritten = SqlSugarBooleanNotRewriter.Rewrite(Expression.Not(member));

        var equal = Assert.IsAssignableFrom<BinaryExpression>(rewritten);
        Assert.Equal(ExpressionType.Equal, equal.NodeType);
        Assert.Same(member, equal.Left);
        Assert.False((bool)((ConstantExpression)equal.Right).Value!);
    }

    [Fact]
    public async Task 取反布尔谓词查询结果正确()
    {
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(Path.GetTempPath(), $"wta-not-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<FlagDbContext>()
            .UseSqlSugar($"Data Source={path}")
            .Options;
        try
        {
            using (var context = new FlagDbContext(options))
            {
                context.Database.EnsureCreated();
            }

            await using (var context = new FlagDbContext(options))
            {
                context.Items.AddRange(
                    new FlagItem { Name = "a", Flag = true },
                    new FlagItem { Name = "b", Flag = false });
                await context.SaveChangesAsync();
            }

            await using (var context = new FlagDbContext(options))
            {
                var notFlagged = await context.Items.Where(item => !item.Flag).ToListAsync();
                Assert.Single(notFlagged);
                Assert.Equal("b", notFlagged[0].Name);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}

/// <summary>取反谓词探针用实体。</summary>
public class FlagItem
{
    public int Id { get; set; }

    [MaxLength(64)]
    public string Name { get; set; } = string.Empty;

    public bool Flag { get; set; }
}

public class FlagDbContext(DbContextOptions<FlagDbContext> options) : DbContext(options)
{
    public DbSet<FlagItem> Items => Set<FlagItem>();
}
