using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 补齐“README 列为已支持、却无测试”的项（功能 ↔ 测试覆盖审计的产物）：
/// <c>LongCount</c>、<c>AsNoTrackingWithIdentityResolution</c>、透传标记
/// （<c>IgnoreAutoIncludes</c> / <c>TagWith</c> / <c>AsQueryable</c>）、<c>EnsureDeleted</c>。
/// </summary>
public class SqlSugarMarkerAndTerminalTests
{
    [Fact]
    public async Task 终止符_LongCount与LongCountAsync()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        Assert.Equal(3L, await context.Users.LongCountAsync());
        Assert.Equal(2L, await context.Users.LongCountAsync(user => user.Name == "Tom"));
        Assert.Equal(3L, context.Users.LongCount());
    }

    [Fact]
    public async Task 透传标记_IgnoreAutoIncludes_TagWith_AsQueryable()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var names = await context.Users
            .TagWith("trace-me")
            .IgnoreAutoIncludes()
            .AsQueryable()
            .Where(user => user.Name == "Tom")
            .OrderBy(user => user.Id)
            .Select(user => user.Name)
            .ToListAsync();

        Assert.Equal(["Tom", "Tom"], names);
    }

    [Fact]
    public async Task AsNoTrackingWithIdentityResolution_按不跟踪处理()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var first = await context.Users.AsNoTrackingWithIdentityResolution().SingleAsync(user => user.Id == 1);
        var second = await context.Users.AsNoTrackingWithIdentityResolution().SingleAsync(user => user.Id == 1);

        // 与 AsNoTracking 一致：不跟踪、也不做“结果集内标识解析/复用实例”
        Assert.Empty(context.ChangeTracker.Entries<TestUser>());
        Assert.NotSame(first, second);
    }

    [Fact]
    public async Task 编译查询_明确报不支持()
    {
        using var database = new SqlSugarTestDatabase();
        using var context = database.CreateContext();

        // 编译查询的表达式来自已编译委托（含未绑定的 DbContext/参数引用），无法识别查询根。
        // 要求：报出**清晰的 NotSupportedException**，而不是内部服务缺失（IQueryContextFactory）或“无法识别表达式节点”这类误导性错误。
        var compiled = EF.CompileQuery((TestDbContext dbContext, string name) => dbContext.Users.Count(item => item.Name == name));
        Assert.Contains("CompileQuery", Assert.Throws<NotSupportedException>(() => compiled(context, "Tom")).Message);

        var compiledAsync = EF.CompileAsyncQuery((TestDbContext dbContext, int id) => dbContext.Users.First(item => item.Id == id));
        var asyncException = await Assert.ThrowsAsync<NotSupportedException>(() => compiledAsync(context, 1));
        Assert.Contains("CompileQuery", asyncException.Message);
    }

    [Fact]
    public async Task 终止符_Last与LastOrDefault()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        // 种子：Id=1 Tom、2 Jerry、3 Tom
        Assert.Equal(3, (await context.Users.OrderBy(user => user.Id).LastAsync()).Id);
        Assert.Equal(3, context.Users.OrderBy(user => user.Id).Last().Id);
        Assert.Equal(3, (await context.Users.Where(user => user.Name == "Tom").OrderBy(user => user.Id).LastAsync()).Id);
        Assert.Equal(3, (await context.Users.LastAsync(user => user.Name == "Tom"))?.Id);

        var empty = context.Users.Where(user => user.Id == 9999).OrderBy(user => user.Id);
        Assert.Null(await empty.LastOrDefaultAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => empty.LastAsync());
    }

    [Fact]
    public async Task 终止符_Contains_实体按主键比较()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        // 与库中主键相同的“另一个实例” → 应按主键判为包含（不能退化为引用相等）
        var hit = new TestUser { Id = 2, Name = "whatever", Age = 0 };
        var miss = new TestUser { Id = 99, Name = "nobody", Age = 0 };

        Assert.True(await context.Users.ContainsAsync(hit));
        Assert.False(await context.Users.ContainsAsync(miss));

        Assert.True(context.Users.Contains(hit));
        Assert.False(context.Users.Contains(miss));
    }

    [Fact]
    public async Task 终止符_Contains_标量投影()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        Assert.True(await context.Users.Select(user => user.Name).ContainsAsync("Tom"));
        Assert.False(await context.Users.Select(user => user.Name).ContainsAsync("Nobody"));

        Assert.True(context.Users.Select(user => user.Name).Contains("Tom"));
        Assert.False(context.Users.Select(user => user.Name).Contains("Nobody"));
    }

    [Fact]
    public async Task Database_EnsureDeleted_删表后可重建()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        // 夹具已建表 → EnsureCreated 返回 false（EF 契约：已存在即 false）
        Assert.False(context.Database.EnsureCreated());

        // EnsureDeleted 的语义是**删掉模型里的表**（不是删库文件）
        Assert.True(context.Database.EnsureDeleted());

        // 删掉后可以重新建起来
        Assert.True(context.Database.EnsureCreated());

        // 再调一次已存在 → false
        Assert.False(context.Database.EnsureCreated());
    }
}
