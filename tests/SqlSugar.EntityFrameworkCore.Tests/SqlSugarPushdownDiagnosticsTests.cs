using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 下推诊断：用 Provider 的 SQL 日志（SqlSugar AOP → ILoggerFactory）判断某形状是**下推成单条 SQL** 还是
/// **客户端兜底（多条 SELECT + 内存求值）**。这是 #3 性能下推的验收工具：
/// 后续把兜底形状改成下推时，这里的断言会从“不含 JOIN / 多条 SQL”翻转为“含 JOIN / 单条 SQL”。
/// </summary>
public class SqlSugarPushdownDiagnosticsTests
{
    [Fact]
    public async Task 探针_SQL日志钩子是否触发()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            var before = SqlSugar.EntityFrameworkCore.SqlSugarClientProvider.SqlLogHookInvocations;

            await using var context = new NaviDbContext(options);
            _ = await context.Users.ToListAsync();

            var after = SqlSugar.EntityFrameworkCore.SqlSugarClientProvider.SqlLogHookInvocations;
            Assert.True(after > before, $"钩子未触发（before={before}, after={after}）");
            Assert.NotEmpty(logs);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>从日志文本里取出 SQL（去掉 Provider 加的前缀）。</summary>
    private static string SqlOf(string logEntry)
        => logEntry.Replace("Executing SqlSugar command: ", string.Empty).Trim();

    [Fact]
    public async Task 集合展开后取自身列_下推为INNER_JOIN()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var names = await context.Users
                .SelectMany(user => user.UserRoles)
                .Select(userRole => userRole.RoleId)
                .ToListAsync();

            Assert.Equal(3, names.Count);
            Assert.Contains(logs, sql => SqlOf(sql).Contains("JOIN", StringComparison.OrdinalIgnoreCase));
            Assert.Single(logs, sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 左连接_已下推为LEFT_JOIN()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var rows = await (from user in context.Users
                              join userRole in context.UserRoles on user.Id equals userRole.UserId into grouped
                              from userRole in grouped.DefaultIfEmpty()
                              select new { user.Name, RoleId = userRole == null ? (int?)null : userRole.RoleId })
                .ToListAsync();

            Assert.Equal(3, rows.Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            Assert.Contains(logs, sql => SqlOf(sql).Contains("LEFT JOIN", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 集合展开后_元素是JOIN后的表_而非根表()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var roles = await context.Users
                .SelectMany(user => user.UserRoles)
                .ToListAsync();

            Assert.Equal(3, roles.Count);

            // “当前元素别名”语义：下推后元素是 JOIN 后的表（UserRole），根表（User）不应被物化。
            // 将来支持 LEFT JOIN（元素仍是外层别名）时，这条保证不会静默改坏 SelectMany 路径。
            Assert.Equal(3, context.ChangeTracker.Entries<NaviUserRole>().Count());
            Assert.Empty(context.ChangeTracker.Entries<NaviUser>());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 集合导航Any_内层引用导航_下推为嵌套EXISTS()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 形状与 backend AuthAppService 同形：o.UserRoles.Any(x => x.Role.Number == v)
            var names = await context.Users
                .Where(user => user.UserRoles.Any(userRole => userRole.Role!.Number == "viewer"))
                .OrderBy(user => user.Id)
                .Select(user => user.Name)
                .ToListAsync();

            Assert.Equal(["u1", "u2"], names);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            Assert.Contains(logs, sql => SqlOf(sql).Contains("EXISTS", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 集合导航Any_已下推为EXISTS()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 形状与 backend StoreOrderAppService 同形：o.Items.Any(i => i.Prop == v)
            var names = await context.Users
                .Where(user => user.UserRoles.Any(userRole => userRole.RoleId == 2))
                .OrderBy(user => user.Id)
                .Select(user => user.Name)
                .ToListAsync();

            Assert.Equal(["u1", "u2"], names);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            Assert.Contains(logs, sql => SqlOf(sql).Contains("EXISTS", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// #3 下推：展开集合后再访问**引用导航**（<c>ur.Role.Number</c>）已下推为**额外 INNER JOIN**
    /// ——表现为**单条 SELECT 且包含 JOIN**。
    /// </summary>
    [Fact]
    public async Task 展开后访问引用导航_已下推为JOIN()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var numbers = await context.Users
                .Where(user => user.Name == "u1")
                .SelectMany(user => user.UserRoles)
                .Select(userRole => userRole.Role!.Number)
                .Distinct()
                .ToListAsync();

            Assert.Equal(["admin", "viewer"], numbers.OrderBy(number => number));

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            Assert.Contains(logs, sql => SqlOf(sql).Contains("JOIN", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 内连接_已下推为INNER_JOIN()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 形状：Queryable.Join（INNER JOIN），结果选择器即投影。
            var rows = await context.Users
                .Join(
                    context.UserRoles,
                    user => user.Id,
                    userRole => userRole.UserId,
                    (user, userRole) => new { user.Name, userRole.RoleId })
                .ToListAsync();

            Assert.Equal(3, rows.Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            Assert.Contains(logs, sql => SqlOf(sql).Contains("JOIN", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 左连接_复合键_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var rows = await (from user in context.Users
                              join userRole in context.UserRoles
                                  on new { A = user.Id, B = user.Id } equals new { A = userRole.UserId, B = userRole.UserId } into grouped
                              from userRole in grouped.DefaultIfEmpty()
                              select new { user.Name, RoleId = userRole == null ? (int?)null : userRole.RoleId })
                .ToListAsync();

            Assert.Equal(3, rows.Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            Assert.Contains(logs, sql => SqlOf(sql).Contains("LEFT JOIN", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 左连接_投影后过滤_非判空谓词_已下推()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-ljf-{Guid.NewGuid():N}.db");
        var logs = new List<string>();
        var options = new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .UseLoggerFactory(new CollectingLoggerFactory(logs))
            .Options;
        try
        {
            using (var context = new NaviDbContext(options))
            {
                context.Database.EnsureCreated();
            }

            using (var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = global::SqlSugar.DbType.Sqlite,
                IsAutoCloseConnection = true
            }))
            {
                client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (1, 'u1')");
                client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (2, 'u2')");
                client.Ado.ExecuteCommand("INSERT INTO navi_roles (Id, Number) VALUES (1, 'r1')");
                client.Ado.ExecuteCommand("INSERT INTO navi_user_roles (Id, UserId, RoleId) VALUES (1, 1, 1)");
            }

            logs.Clear();
            await using var context2 = new NaviDbContext(options);

            // 投影被编译器融合进结果选择器（无独立 Select）→ Provider 先“反融合”再下推为单条 LEFT JOIN。
            var rows = await (from user in context2.Users
                              join userRole in context2.UserRoles on user.Id equals userRole.UserId into grouped
                              from userRole in grouped.DefaultIfEmpty()
                              select new { user.Name, RoleId = userRole == null ? (int?)null : userRole.RoleId })
                .Where(row => row.Name == "u1")
                .ToListAsync();

            Assert.True(rows.Count == 1, $"行数不符：{rows.Count}");

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            Assert.Contains(logs, sql => SqlOf(sql).Contains("LEFT JOIN", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 左连接_投影后再过滤_含判空_回退但结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 投影里的“计算表达式与 null 比较”SqlSugar 无法安全下推（会把 null 绑成字符串 'NULL'）→ 回退（结果正确）。
            var rows = await (from user in context.Users
                              join userRole in context.UserRoles on user.Id equals userRole.UserId into grouped
                              from userRole in grouped.DefaultIfEmpty()
                              select new { user.Name, RoleId = userRole == null ? (int?)null : userRole.RoleId })
                .Where(row => row.RoleId != null)
                .ToListAsync();

            Assert.Equal(3, rows.Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects >= 2, $"预期客户端兜底，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 内连接_链式Join_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 链式 Join（from a join b join c）：期望单条 SELECT 两级 JOIN。
            var rows = await context.Users
                .Join(context.UserRoles, user => user.Id, userRole => userRole.UserId, (user, userRole) => new { user, userRole })
                .Join(context.Roles, row => row.userRole.RoleId, role => role.Id, (row, role) => new { row.user.Name, role.Number })
                .ToListAsync();

            Assert.Equal(3, rows.Count);
            Assert.Equal(new[] { "u1:admin", "u1:viewer", "u2:viewer" }, rows.Select(row => $"{row.Name}:{row.Number}").OrderBy(text => text));

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task Contains可查询_常量或闭包源_已下推为EXISTS()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 与 GenericAppService.BuildLocalizedSearchExpression 同形：
            //   matchedIds.Contains(e.Id) || (!hasLocIds.Contains(e.Id) && e.Prop.Contains(value))
            // 其中子查询由 Expression.Constant(子查询) / 捕获的 IQueryable 传入。
            var matched = context.UserRoles.Where(userRole => userRole.RoleId == 2).Select(userRole => userRole.UserId);
            var hasLoc = context.UserRoles.Where(userRole => userRole.RoleId == 1).Select(userRole => userRole.UserId);

            var names = await context.Users
                .Where(user => matched.Contains(user.Id) || (!hasLoc.Contains(user.Id) && user.Name.Contains("u")))
                .Select(user => user.Name)
                .ToListAsync();

            Assert.Equal(new[] { "u1", "u2" }, names.OrderBy(name => name));

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 查询失败_异常落到宿主日志_且SQL以Information级可见()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            _ = await context.Users.ToListAsync();   // 正常查询 → SQL 日志

            // 强制一个 Provider 不支持的形状（Cast 到无继承关系的类型 → NotSupportedException）
            await Assert.ThrowsAnyAsync<Exception>(() => context.Users.Cast<NaviRole>().ToListAsync());

            // SQL 以 **Information** 级记录（对齐 EFCore.Database.Command 默认级别 → 宿主默认配置可见）
            Assert.Contains(logs, entry => entry.StartsWith("Executing SqlSugar command", StringComparison.Ordinal)
                                           && entry.EndsWith("[level=Information]", StringComparison.Ordinal));

            // 失败时异常落到宿主日志（宿主中间件只回 500、不记异常，排障要靠这条）
            Assert.Contains(logs, entry => entry.Contains("SqlSugar Provider 查询失败", StringComparison.Ordinal)
                                           && entry.EndsWith("[level=Error]", StringComparison.Ordinal));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 异步流_实体投影_结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var names = new List<string>();
            await foreach (var user in context.Users.OrderBy(user => user.Id).AsAsyncEnumerable())
            {
                names.Add(user.Name);
            }

            Assert.Equal(new[] { "u1", "u2" }, names);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 异步流_匿名投影_仍可用()
    {
        var (databasePath, options, _) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var names = new List<string>();
            await foreach (var row in context.Users.OrderBy(user => user.Id).Select(user => new { user.Name }).AsAsyncEnumerable())
            {
                names.Add(row.Name);
            }

            Assert.Equal(new[] { "u1", "u2" }, names);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// 事务内用 Provider 的 <c>AsAsyncEnumerable</c> 读，**不得丢写入**。
    /// 实测背景：SqlSugar <c>GetAsyncEnumerable</c> 结束会无条件 <c>Ado.Close()</c> → 关掉进行中的事务 → 写入丢；
    /// 故 Provider 在“有活动事务”时回退物化路径（见 <c>SqlSugarQueryEngine.Materialize</c> 注释）。
    /// </summary>
    [Fact]
    public async Task 事务内_异步流读不丢写入()
    {
        var (databasePath, options, _) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);
            await using var transaction = await context.Database.BeginTransactionAsync();

            var created = new NaviUser { Name = "tx-user" };
            context.Users.Add(created);
            await context.SaveChangesAsync();

            // 同一事务内用异步流读（走 Provider 的 AsAsyncEnumerable；事务内应回退物化）
            var streamed = new List<string>();
            await foreach (var user in context.Users.IgnoreQueryFilters().AsAsyncEnumerable())
            {
                streamed.Add(user.Name);
            }

            Assert.Contains("tx-user", streamed);

            await transaction.CommitAsync();

            var visible = await context.Users.IgnoreQueryFilters().CountAsync(user => user.Id == created.Id, CancellationToken.None);
            Assert.True(visible == 1, $"事务内异步流读后写入应保留，实际 visible={visible}（streamed={streamed.Count}）");

            // 事务结束后用**全新 context/连接**再次确认最终状态（不只看事务内）
            await using (var verify = new NaviDbContext(options))
            {
                Assert.Equal(1, await verify.Users.IgnoreQueryFilters().CountAsync(user => user.Id == created.Id, CancellationToken.None));
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// 异步流枚举**过程中再次查询**（很常见：循环里查库）——不得报错。
    /// 实测：这条正是“真流式”不可用的第二个原因（真流式时连接/reader 被占着，嵌套查询关闭连接会 NRE）。
    /// </summary>
    [Fact]
    public async Task 异步流枚举中再次查询_不报错()
    {
        var (databasePath, options, _) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);
            var hits = new List<string>();

            await foreach (var user in context.Users.OrderBy(u => u.Id).AsAsyncEnumerable())
            {
                var count = await context.Users.CountAsync(CancellationToken.None);
                hits.Add($"{user.Name}:{count}");
            }

            Assert.Equal(new[] { "u1:2", "u2:2" }, hits);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// 特征化 SqlSugar 缺陷：**事务内**用原生 <c>GetAsyncEnumerable</c> 会丢写入（它结束无条件 <c>Ado.Close()</c>）；
    /// 唯一的差异变量就是这次 Close —— 关掉 auto-close 就不丢。这是 Provider 加“事务闸门”的根据。
    /// </summary>
    [Fact]
    public async Task SqlSugar缺陷特征化_事务内GetAsyncEnumerable丢写入_关掉AutoClose则不丢()
    {
        var (databasePath, options, _) = CreateDatabase();
        try
        {
            var visible = new Dictionary<string, int>();
            foreach (var autoClose in new[] { true, false })
            {
                foreach (var streaming in new[] { false, true })
                {
                    var name = $"p-{(autoClose ? "ac" : "na")}-{(streaming ? "st" : "li")}";
                    await using (var context = new NaviDbContext(options))
                    {
                        var client = context.GetService<SqlSugar.EntityFrameworkCore.SqlSugarClientProvider>().Client;
                        client.CurrentConnectionConfig.IsAutoCloseConnection = autoClose;
                        client.Ado.BeginTran();
                        await client.Insertable(new NaviUser { Name = name }).ExecuteCommandAsync();

                        if (streaming)
                        {
                            await foreach (var _ in client.Queryable<NaviUser>().GetAsyncEnumerable())
                            {
                            }
                        }
                        else
                        {
                            _ = await client.Queryable<NaviUser>().ToListAsync(CancellationToken.None);
                        }

                        client.Ado.CommitTran();
                    }

                    await using (var verify = new NaviDbContext(options))
                    {
                        visible[name] = await verify.Users.IgnoreQueryFilters().CountAsync(u => u.Name == name, CancellationToken.None);
                    }
                }
            }

            Assert.Equal(1, visible["p-ac-li"]);   // autoClose 开 + 物化 → 保留
            Assert.Equal(0, visible["p-ac-st"]);   // autoClose 开 + 流式 → 丢（唯一变量是 Close）
            Assert.Equal(1, visible["p-na-li"]);   // autoClose 关 + 物化 → 保留
            Assert.Equal(1, visible["p-na-st"]);   // autoClose 关 + 流式 → 保留
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }
    /// <summary>
    /// 特征化 SqlSugar 缺陷（真流式不可用的第二个原因）：用原生 <c>GetAsyncEnumerable</c> 真流式枚举时，
    /// **枚举过程中再发起查询** → 它仍占着连接/reader，关闭（仍有活动 reader 的）连接时 <c>SqliteConnection.Close()</c> 抛 NullReferenceException。
    /// 故 Provider 不走真流式（先物化再产出，嵌套查询安全）。
    /// </summary>
    [Fact]
    public async Task SqlSugar缺陷特征化_流式枚举中再查询会NRE()
    {
        var (databasePath, options, _) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);
            var client = context.GetService<SqlSugar.EntityFrameworkCore.SqlSugarClientProvider>().Client;

            var exception = await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                await foreach (var item in client.Queryable<NaviUser>().GetAsyncEnumerable())
                {
                    _ = item;
                    _ = await client.Queryable<NaviUser>().ToListAsync(CancellationToken.None);
                }
            });

            Assert.IsType<NullReferenceException>(exception);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>关掉自动开连接（<c>IsAutoCloseConnection=false</c>）时：建表/写入/事务/查询仍可用。</summary>
    [Fact]
    public async Task 关闭自动开连接_读写与事务仍可用()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-acf-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar($"Data Source={databasePath}", DbType.Sqlite, isAutoCloseConnection: false)
            .Options;
        try
        {
            await using (var context = new NaviDbContext(options))
            {
                context.Database.EnsureCreated();

                await using var transaction = await context.Database.BeginTransactionAsync();
                context.Users.Add(new NaviUser { Name = "acf" });
                await context.SaveChangesAsync();
                await transaction.CommitAsync();
            }

            await using (var verify = new NaviDbContext(options))
            {
                Assert.Equal(1, await verify.Users.CountAsync(user => user.Name == "acf", CancellationToken.None));
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 内连接_同类型自连接_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 同一张表 Join 两次（自连接）：需两个不同表别名。
            var rows = await context.Users
                .Join(context.Users, left => left.Id, right => right.Id, (left, right) => new { Left = left.Name, Right = right.Name })
                .ToListAsync();

            Assert.Equal(2, rows.Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Theory]
    [InlineData("where")]
    [InlineData("orderby")]
    public async Task 内连接_投影后再过滤排序_已下推(string kind)
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 投影被编译器融合进 Join 的结果选择器 → 反融合后下推为单条 INNER JOIN。
            var joined = context.Users.Join(
                context.UserRoles,
                user => user.Id,
                userRole => userRole.UserId,
                (user, userRole) => new { user.Name, userRole.RoleId });

            var rows = kind == "where"
                ? await joined.Where(row => row.Name == "u1").ToListAsync()
                : await joined.OrderBy(row => row.Name).ToListAsync();

            Assert.True(rows.Count == (kind == "where" ? 2 : 3), $"行数不符：{rows.Count}");

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 内连接_复合键_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 复合（匿名类型）键：两侧按位置配对拼接 ON 条件。
            var rows = await context.Users
                .Join(
                    context.UserRoles,
                    user => new { user.Id, Mirror = user.Id },
                    userRole => new { Id = userRole.UserId, Mirror = userRole.UserId },
                    (user, userRole) => new { user.Name, userRole.RoleId })
                .ToListAsync();

            Assert.Equal(3, rows.Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupJoin_分组被聚合消费_已下推为标量子查询()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var rows = await context.Users
                .GroupJoin(
                    context.UserRoles,
                    user => user.Id,
                    userRole => userRole.UserId,
                    (user, userRoles) => new { user.Name, Count = userRoles.Count() })
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.Equal(2, rows.Single(row => row.Name == "u1").Count);
            Assert.Equal(1, rows.Single(row => row.Name == "u2").Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupJoin_Any谓词_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var rows = await context.Users
                .GroupJoin(
                    context.UserRoles,
                    user => user.Id,
                    userRole => userRole.UserId,
                    (user, userRoles) => new { user.Name, HasAdmin = userRoles.Any(userRole => userRole.RoleId == 1) })
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.True(rows.Single(row => row.Name == "u1").HasAdmin);
            Assert.False(rows.Single(row => row.Name == "u2").HasAdmin);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupJoin_分组当集合使用_回退且结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 分组被物化为集合（非聚合）→ 不改写，整链回退客户端求值。
            var rows = await context.Users
                .GroupJoin(
                    context.UserRoles,
                    user => user.Id,
                    userRole => userRole.UserId,
                    (user, userRoles) => new { user.Name, RoleIds = userRoles.Select(userRole => userRole.RoleId).OrderBy(id => id).ToList() })
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.Equal([1, 2], rows.Single(row => row.Name == "u1").RoleIds);
            Assert.Equal([2], rows.Single(row => row.Name == "u2").RoleIds);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects >= 2, $"预期客户端兜底，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupJoin_内侧源带Select_回退且结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 内侧源带 Select → 分组连接改写器闸门不放行，整链回退客户端求值（结果仍正确）。
            var rows = await context.Users
                .GroupJoin(
                    context.UserRoles.Select(userRole => new { userRole.UserId, userRole.RoleId }),
                    user => user.Id,
                    inner => inner.UserId,
                    (user, inner) => new { user.Name, Count = inner.Count() })
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.Equal(2, rows.Single(row => row.Name == "u1").Count);
            Assert.Equal(1, rows.Single(row => row.Name == "u2").Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects >= 2, $"预期客户端兜底，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task GroupJoin_内侧带过滤_并入子查询_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 内侧源的 Where 已并入相关子查询。
            var rows = await context.Users
                .GroupJoin(
                    context.UserRoles.Where(userRole => userRole.RoleId == 2),
                    user => user.Id,
                    userRole => userRole.UserId,
                    (user, userRoles) => new { user.Name, Count = userRoles.Count() })
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.Equal(1, rows.Single(row => row.Name == "u1").Count);
            Assert.Equal(1, rows.Single(row => row.Name == "u2").Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 左连接_投影前带过滤与排序_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 透明标识符（C# 匿名类型）上的 Where（列谓词）/OrderBy + 结尾 Select：已下推为单条 LEFT JOIN。
            var rows = await (from user in context.Users
                              join userRole in context.UserRoles on user.Id equals userRole.UserId into group_
                              from userRole in group_.DefaultIfEmpty()
                              where userRole.RoleId == 2
                              orderby user.Id, userRole.Id
                              select new { user.Name, userRole.RoleId })
                .ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.Equal(new[] { "u1:2", "u2:2" }, rows.Select(row => $"{row.Name}:{row.RoleId}"));

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            Assert.Contains(logs, sql => SqlOf(sql).Contains("LEFT JOIN", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// `where b != null`（实体与 null 比较）——Provider 已改写为主键判空（`b.Key IS NOT NULL`）并下推。
    /// </summary>
    [Fact]
    public async Task 左连接_投影前带实体判空_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var rows = await (from user in context.Users
                              join userRole in context.UserRoles on user.Id equals userRole.UserId into group_
                              from userRole in group_.DefaultIfEmpty()
                              where userRole != null
                              orderby user.Id
                              select new { user.Name, userRole.RoleId })
                .ToListAsync();

            Assert.Equal(3, rows.Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            Assert.Contains(logs, sql => SqlOf(sql).Contains("IS NOT NULL", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 投影之后再过滤_已下推()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // 投影之后再过滤：已“安全交换”为 过滤在前、投影在后（SqlSugar 不能投影后再过滤）。
            var names = await context.Users
                .Select(user => user.Name)
                .Where(name => name == "u1")
                .ToListAsync();

            Assert.Equal(["u1"], names);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            var sourceSql = logs.Select(SqlOf).First(sql => sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("WHERE", sourceSql, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>投影后过滤：**匿名投影**（`Select(u =&gt; new {{ ... }})`）也能安全交换后下推。</summary>
    [Theory]
    [InlineData("where")]
    [InlineData("orderby")]
    public async Task 投影之后再过滤_匿名投影_已下推(string kind)
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            var projected = context.Users.Select(user => new { user.Name, user.Id });
            var rows = kind == "where"
                ? await projected.Where(row => row.Name == "u1").ToListAsync()
                : await projected.OrderBy(row => row.Name).ToListAsync();

            Assert.Equal(kind == "where" ? 1 : 2, rows.Count);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期下推为单条 SELECT，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>
    /// 投影后过滤/排序：投影或谓词含**非白名单调用**时不交换（保持回退，结果正确）。
    /// </summary>
    [Fact]
    public async Task 投影之后再过滤_含非白名单调用_回退且结果正确()
    {
        var (databasePath, options, logs) = CreateDatabase();
        try
        {
            await using var context = new NaviDbContext(options);

            // ToUpperInvariant 不在白名单 → 不交换（保持客户端兜底，结果正确）。
            var names = await context.Users
                .Select(user => user.Name)
                .Where(name => name.ToUpperInvariant() == "U1")
                .ToListAsync();

            Assert.Equal(["u1"], names);

            var selects = logs.Count(sql => SqlOf(sql).StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.True(selects == 1, $"预期单条取回源行，实际 {selects} 条：{string.Join(" | ", logs.Select(SqlOf))}");
            var sourceSql = logs.Select(SqlOf).First(sql => sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain("WHERE", sourceSql, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<NaviDbContext> Options, List<string> Logs) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-pushdown-{Guid.NewGuid():N}.db");

        var logs = new List<string>();
        var options = new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .UseLoggerFactory(new CollectingLoggerFactory(logs))
            .Options;

        using (var context = new NaviDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO navi_roles (Id, Number) VALUES (1, 'admin')");
        client.Ado.ExecuteCommand("INSERT INTO navi_roles (Id, Number) VALUES (2, 'viewer')");
        client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (1, 'u1')");
        client.Ado.ExecuteCommand("INSERT INTO navi_users (Id, Name) VALUES (2, 'u2')");
        client.Ado.ExecuteCommand("INSERT INTO navi_user_roles (Id, UserId, RoleId) VALUES (1, 1, 1)");
        client.Ado.ExecuteCommand("INSERT INTO navi_user_roles (Id, UserId, RoleId) VALUES (2, 1, 2)");
        client.Ado.ExecuteCommand("INSERT INTO navi_user_roles (Id, UserId, RoleId) VALUES (3, 2, 2)");

        logs.Clear();
        return (databasePath, options, logs);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }

    /// <summary>把 Debug 级日志（含 SQL）收集到列表里的最简 ILoggerFactory。</summary>
    private sealed class CollectingLoggerFactory(List<string> logs) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName) => new CollectingLogger(logs, categoryName);

        public void Dispose()
        {
        }
    }

    private sealed class CollectingLogger(List<string> logs, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (categoryName == "SqlSugar.EntityFrameworkCore.Database.Command")
            {
                logs.Add($"{formatter(state, exception)} [level={logLevel}]");
            }
        }
    }
}
