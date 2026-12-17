using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// **与 EF 官方 SQLite Provider 的结果对照**（README 把 `EFCore.Sqlite` 定为行为基准）：
/// 同一份 SQLite 数据、同一个查询形状，两边分别执行并比对。
/// 结论（实测）：EF 支持的形状结果**完全一致**；个别形状 **EF 自己报
/// “requires SQL APPLY, not supported on SQLite”**，而我们可运行（“更宽松”，非不一致）。
/// </summary>
public class SqlSugarEfSqliteParityTests
{
    [Fact]
    public async Task EF支持的形状_结果与我们一致()
    {
        using var database = new ParityDatabase();

        // ① 多级链 Parent→Items→SubItems（我们下推为多级 INNER JOIN）
        await AssertSame(database, context => context.Parents
            .SelectMany(parent => parent.Items)
            .SelectMany(item => item.SubItems)
            .Select(sub => $"{sub.Id}")
            .ToListAsync());

        // ② 投影后再过滤（我们走客户端兜底）
        await AssertSame(database, context => context.Parents
            .Select(parent => parent.Name)
            .Where(name => name != "p2")
            .ToListAsync());

        // ③ 左连接（我们下推为 LEFT JOIN）
        await AssertSame(database, async context =>
        {
            var rows = await (from parent in context.Parents
                              join item in context.Items on parent.Id equals item.ParentId into grouped
                              from item in grouped.DefaultIfEmpty()
                              select new { parent.Id, ItemId = item == null ? (int?)null : item.Id })
                .ToListAsync();
            return rows.Select(row => $"{row.Id}:{row.ItemId?.ToString() ?? "null"}").ToList();
        });
    }

    [Fact]
    public async Task 回退与边界形状_与EF对照()
    {
        using var database = new ParityDatabase();

        async Task Check(string label, Func<ParityDbContext, Task<List<string>>> shape)
        {
            try
            {
                await AssertSame(database, shape);
            }
            catch (Exception exception)
            {
                throw new Exception($"形状 {label}：{exception.Message}", exception);
            }
        }

        // ① Join 之后再过滤（投影结果上的过滤）
        await Check("①Join后过滤", async context => (await context.Parents
            .Join(context.Items, parent => parent.Id, item => item.ParentId, (parent, item) => new { parent.Name, ItemId = item.Id })
            .Where(row => row.ItemId > 1)
            .ToListAsync())
            .Select(row => $"{row.Name}:{row.ItemId}")
            .ToList());

        // ② Join 之后再排序
        await Check("②Join后排序", async context => (await context.Parents
            .Join(context.Items, parent => parent.Id, item => item.ParentId, (parent, item) => new { parent.Name, ItemId = item.Id })
            .OrderByDescending(row => row.ItemId)
            .ToListAsync())
            .Select(row => $"{row.Name}:{row.ItemId}")
            .ToList());

        // ③ 左连接之后再过滤（投影结果）
        await Check("③左连接后过滤", async context => (await (from parent in context.Parents
                                                        join item in context.Items on parent.Id equals item.ParentId into grouped
                                                        from item in grouped.DefaultIfEmpty()
                                                        select new { parent.Id, ItemId = item == null ? (int?)null : item.Id })
            .Where(row => row.ItemId != null)
            .ToListAsync())
            .Select(row => $"{row.Id}:{row.ItemId}")
            .ToList());

        // ④ 同类型自连接（Queryable.Join 两侧同实体）
        await Check("④同类型自连接", async context => (await context.Items
            .Join(context.Items, left => left.Id, right => right.ParentId, (left, right) => $"{left.Id}:{right.Id}")
            .ToListAsync())
            .ToList());

        // ⑤ 嵌套 Join
        await Check("⑤嵌套Join", async context => (await context.Parents
            .Join(context.Items, parent => parent.Id, item => item.ParentId, (parent, item) => new { parent.Id, ItemId = item.Id })
            .Join(context.SubItems, row => row.ItemId, subItem => subItem.ItemId, (row, subItem) => $"{row.Id}:{subItem.Id}")
            .ToListAsync())
            .ToList());

        // ⑥ 多列（复合）键 Join
        await Check("⑥多列键Join", async context => (await context.Parents
            .Join(
                context.Items,
                parent => new { parent.Id, Mirror = parent.Id },
                item => new { Id = item.ParentId, Mirror = item.ParentId },
                (parent, item) => $"{parent.Id}:{item.Id}")
            .ToListAsync())
            .ToList());
    }

    [Fact]
    public async Task 自引用展开_与EF一致()
    {
        using var database = new ParityDatabase();

        // 自引用集合导航（Children 与根同一类型；同一张表 JOIN 两次）。
        Func<ParityDbContext, Task<List<string>>> shape = async context => (await context.Nodes
            .SelectMany(node => node.Children)
            .Select(child => child.Name)
            .ToListAsync())
            .ToList();

        await AssertSame(database, shape);

        // 确实下推为**单条** SQL（而非客户端兜底）。
        var before = SqlSugar.EntityFrameworkCore.SqlSugarClientProvider.SqlLogHookInvocations;
        await using (var sugar = database.CreateSugarContext())
        {
            _ = await shape(sugar);
        }

        Assert.True(SqlSugar.EntityFrameworkCore.SqlSugarClientProvider.SqlLogHookInvocations - before == 1, "预期自引用展开下推为单条 SQL");

        // 自引用多跳（Parent.Children）：中间可选引用导航 + 同表重复。
        await AssertSame(database, async context => (await context.Nodes
            .SelectMany(node => node.Parent!.Children)
            .Select(child => child.Name)
            .ToListAsync())
            .ToList());
    }

    [Fact]
    public async Task 字符串IndexOf_与EF一致()
    {
        using var database = new ParityDatabase();

        // SqlSugar 原生把 string.IndexOf 翻成 INSTR（1-based）却**漏减 1** → 差一位；
        // Provider 改写为 SqlFunc.CharIndexNew(...) - 1，对齐 CLR 的 0-based。
        await AssertSame(database, async context => (await context.Parents
            .Where(parent => parent.Name.IndexOf("1") == 1)
            .Select(parent => parent.Name)
            .ToListAsync())
            .ToList());
    }

    /// <summary>
    /// EF Core（Sqlite）基准对“A 层疑点形状”的支持情况 —— 用于判定“是不是我们的缺口”
    /// （项目规则第 3 步：EF 也报错的形状不是我们的缺口）。
    /// 固化为断言：EF 升级若改变行为，此处会失败并提醒重评矩阵。
    /// </summary>
    [Fact]
    public async Task EF基准_A层形状支持情况()
    {
        using var database = new ParityDatabase();

        async Task<bool> Supports(Func<ParityDbContext, Task> action)
        {
            await using var context = database.CreateEfContext();
            try
            {
                await action(context);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        Assert.True(await Supports(context => Task.FromResult(context.Parents.Union(context.Parents).ToList())), "Union");
        Assert.True(await Supports(context => Task.FromResult(context.Parents.Concat(context.Parents).ToList())), "Concat");
        Assert.True(await Supports(context => Task.FromResult(context.Parents.Intersect(context.Parents).ToList())), "Intersect");
        Assert.True(await Supports(context => Task.FromResult(context.Parents.Except(context.Parents).ToList())), "Except");

        // Reverse：EF 要求有 ORDER BY；无排序时 EF 自己也报错 → 无排序不是我们的缺口
        Assert.False(await Supports(context => Task.FromResult(context.Parents.Reverse().ToList())), "Reverse 无排序");
        Assert.True(await Supports(context => Task.FromResult(context.Parents.OrderBy(p => p.Id).Reverse().ToList())), "Reverse 有排序");

        // SequenceEqual：EF 不支持 → 非我们的缺口
        Assert.False(await Supports(context => Task.FromResult(context.Parents.SequenceEqual(context.Parents))), "SequenceEqual");

        Assert.True(await Supports(context => Task.FromResult(context.Parents.DefaultIfEmpty().ToList())), "DefaultIfEmpty 独立");
        Assert.True(await Supports(context => context.Items.SelectMany(item => context.SubItems).ToListAsync()), "非导航 SelectMany");
        Assert.True(await Supports(context => context.Parents.ContainsAsync(context.Parents.First())), "Contains 实体终结算子");

        // Contains 多成员：EF 不支持 → 非我们的缺口
        Assert.False(await Supports(context => Task.FromResult(context.Items
            .Select(item => new { item.ParentId, item.Id })
            .Contains(new { ParentId = 1, Id = 1 }))), "Contains 多成员");
    }

    [Fact]
    public async Task 分组连接_分组物化为集合_与EF一致()
    {
        using var database = new ParityDatabase();

        Func<ParityDbContext, Task<List<string>>> shape = async context =>
        {
            var rows = await context.Parents
                .GroupJoin(
                    context.Items,
                    parent => parent.Id,
                    item => item.ParentId,
                    (parent, items) => new { parent.Id, ItemIds = items.Select(item => item.Id).OrderBy(id => id).ToList() })
                .ToListAsync();
            return rows.Select(row => $"{row.Id}:{string.Join(",", row.ItemIds)}").ToList();
        };

        await AssertSame(database, shape);

        // 判定归属：各自执行时的**SQL 条数**（EF 用 JOIN 单查询 + 内存分组，我们用两条 SELECT + 内存分组）。
        var efCounter = new CommandCounter();
        await using (var efContext = database.CreateEfContext(efCounter))
        {
            _ = await shape(efContext);
        }

        var before = SqlSugarClientProvider.SqlLogHookInvocations;
        await using (var sugarContext = database.CreateSugarContext())
        {
            _ = await shape(sugarContext);
        }

        var ours = SqlSugarClientProvider.SqlLogHookInvocations - before;
        Assert.True(efCounter.Count >= 1);
        // 实测（2026-10-09，EF Core 10.0.12）：EF 用 1 条 SQL（JOIN + 内存分组）；我们 2 条 SELECT + 内存分组。
        // 结果一致（AssertSame 已比），差异仅在多一次往返。
        Assert.True(ours >= 2, $"预期我们侧为两条 SELECT（取回行后内存分组），实际 {ours}");
    }

    [Fact]
    public async Task EF不支持的形状_我们可运行_属更宽松()
    {
        using var database = new ParityDatabase();

        // 选择器内再投影：EF 报“需要 SQL APPLY（SQLite 不支持）”
        var efRejected = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => database.CreateEfContext()
            .Parents
            .SelectMany(parent => parent.Items.Select(item => $"{parent.Name}:{item.Id}"))
            .ToListAsync());
        Assert.Contains("APPLY", efRejected.Message, StringComparison.OrdinalIgnoreCase);

        // 同一形状我们可运行
        await using var context = database.CreateSugarContext();
        var ours = await context.Parents
            .SelectMany(parent => parent.Items.Select(item => $"{parent.Name}:{item.Id}"))
            .ToListAsync();
        Assert.Equal(["p1:1", "p1:2", "p2:3"], ours.OrderBy(item => item));

        // 多跳集合选择器（引用导航 + 集合导航）：EF 同样报 APPLY
        var efRejected2 = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => database.CreateEfContext()
            .Parents
            .SelectMany(parent => parent.Items.SelectMany(item => item.SubItems).Select(sub => $"{parent.Id}-{sub.Id}"))
            .ToListAsync());
        Assert.Contains("APPLY", efRejected2.Message, StringComparison.OrdinalIgnoreCase);

        await using var context2 = database.CreateSugarContext();
        var ours2 = await context2.Parents
            .SelectMany(parent => parent.Items.SelectMany(item => item.SubItems).Select(sub => $"{parent.Id}-{sub.Id}"))
            .ToListAsync();
        Assert.Equal(["1-1", "1-2", "2-3"], ours2.OrderBy(item => item));
    }

    private static async Task AssertSame(ParityDatabase database, Func<ParityDbContext, Task<List<string>>> shape)
    {
        var ef = (await shape(database.CreateEfContext())).OrderBy(item => item).ToList();
        var sugar = (await shape(database.CreateSugarContext())).OrderBy(item => item).ToList();
        Assert.Equal(ef, sugar);
    }

    /// <summary>统计 EF 发出的读命令条数。</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Count++;
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class ParityDatabase : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"wta-sugar-parity-{Guid.NewGuid():N}.db");

        public ParityDatabase()
        {
            SqliteConnection.ClearAllPools();

            // 用 SqlSugar Provider 建表（与 EF 读同一份库文件）
            using (var context = CreateSugarContext())
            {
                context.Database.EnsureCreated();
            }

            using var connection = new SqliteConnection($"Data Source={_path}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO parity_parents (Id, Name) VALUES (1, 'p1');
                INSERT INTO parity_parents (Id, Name) VALUES (2, 'p2');
                INSERT INTO parity_parents (Id, Name) VALUES (3, 'p3');
                INSERT INTO parity_items (Id, ParentId) VALUES (1, 1);
                INSERT INTO parity_items (Id, ParentId) VALUES (2, 1);
                INSERT INTO parity_items (Id, ParentId) VALUES (3, 2);
                INSERT INTO parity_sub_items (Id, ItemId) VALUES (1, 1);
                INSERT INTO parity_sub_items (Id, ItemId) VALUES (2, 1);
                INSERT INTO parity_sub_items (Id, ItemId) VALUES (3, 3);
                INSERT INTO parity_nodes (Id, ParentId, Name) VALUES (1, NULL, 'a');
                INSERT INTO parity_nodes (Id, ParentId, Name) VALUES (2, 1, 'b');
                INSERT INTO parity_nodes (Id, ParentId, Name) VALUES (3, 1, 'c');
                INSERT INTO parity_nodes (Id, ParentId, Name) VALUES (4, 2, 'd');
                """;
            command.ExecuteNonQuery();
        }

        public ParityDbContext CreateEfContext()
            => new(new DbContextOptionsBuilder<ParityDbContext>().UseSqlite($"Data Source={_path}").Options);

        public ParityDbContext CreateEfContext(DbCommandInterceptor interceptor)
            => new(new DbContextOptionsBuilder<ParityDbContext>().UseSqlite($"Data Source={_path}").AddInterceptors(interceptor).Options);

        public ParityDbContext CreateSugarContext()
            => new(new DbContextOptionsBuilder<ParityDbContext>().UseSqlSugar($"Data Source={_path}").Options);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(_path); } catch { }
        }
    }
}

[System.ComponentModel.DataAnnotations.Schema.Table("parity_parents")]
public class ParityParent
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<ParityItem> Items { get; set; } = [];
}

[System.ComponentModel.DataAnnotations.Schema.Table("parity_items")]
public class ParityItem
{
    public int Id { get; set; }

    public int ParentId { get; set; }

    public List<ParitySubItem> SubItems { get; set; } = [];
}

[System.ComponentModel.DataAnnotations.Schema.Table("parity_sub_items")]
public class ParitySubItem
{
    public int Id { get; set; }

    public int ItemId { get; set; }
}

/// <summary>自引用模型（同一张表既是父又是子）：<c>Parent</c> / <c>Children</c>。</summary>
[System.ComponentModel.DataAnnotations.Schema.Table("parity_nodes")]
public class ParityNode
{
    public int Id { get; set; }

    public int? ParentId { get; set; }

    public string Name { get; set; } = string.Empty;

    public ParityNode? Parent { get; set; }

    public List<ParityNode> Children { get; set; } = [];
}

public class ParityDbContext(DbContextOptions<ParityDbContext> options) : DbContext(options)
{
    public DbSet<ParityParent> Parents => Set<ParityParent>();

    public DbSet<ParityItem> Items => Set<ParityItem>();

    public DbSet<ParitySubItem> SubItems => Set<ParitySubItem>();

    public DbSet<ParityNode> Nodes => Set<ParityNode>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ParityParent>()
            .HasMany(parent => parent.Items)
            .WithOne()
            .HasForeignKey(item => item.ParentId);

        modelBuilder.Entity<ParityItem>()
            .HasMany(item => item.SubItems)
            .WithOne()
            .HasForeignKey(subItem => subItem.ItemId);

        modelBuilder.Entity<ParityNode>()
            .HasMany(node => node.Children)
            .WithOne(node => node.Parent)
            .HasForeignKey(node => node.ParentId)
            .IsRequired(false);
    }
}
