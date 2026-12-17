using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>查询运算符与聚合的补充验证（Distinct / 聚合 / All / Contains / ElementAt）。</summary>
public class SqlSugarQueryOperatorTests
{
    [Fact]
    public async Task Distinct_去重()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var names = await context.Users
            .OrderBy(x => x.Id)
            .Select(x => x.Name)
            .Distinct()
            .ToListAsync();

        Assert.Equal(2, names.Count);
        Assert.Contains("Tom", names);
        Assert.Contains("Jerry", names);
    }

    [Fact]
    public async Task 聚合_Sum_Min_Max_Average()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        Assert.Equal(72, await context.Users.SumAsync(x => x.Age));
        Assert.Equal(20, await context.Users.MinAsync(x => x.Age));
        Assert.Equal(30, await context.Users.MaxAsync(x => x.Age));

        // EF 语义：整型求平均返回 double
        Assert.Equal(24d, await context.Users.AverageAsync(x => x.Age));
    }

    [Fact]
    public async Task 聚合_带过滤条件()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        Assert.Equal(50, await context.Users.Where(x => x.Name == "Tom").SumAsync(x => x.Age));
        Assert.Equal(30, await context.Users.Where(x => x.Name == "Tom").MaxAsync(x => x.Age));
    }

    [Fact]
    public async Task All_等价于不存在反例()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        Assert.True(await context.Users.AllAsync(x => x.Age > 10));
        Assert.False(await context.Users.AllAsync(x => x.Age > 25));
    }

    [Fact]
    public async Task 投影之后再过滤_安全交换下推且结果正确()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        // EF 支持该形状；SqlSugar 无法解析非实体列 → 改为“过滤在前、投影在后”的安全交换后下推。
        var names = await context.Users.Select(x => x.Name).Where(name => name == "Tom").ToListAsync();

        Assert.Equal(["Tom", "Tom"], names);

        // 已下推（单条 SQL）：源实体不会被物化。
        Assert.Empty(context.ChangeTracker.Entries<TestUser>());
    }

    [Fact]
    public async Task ElementAt_按下标取值()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var ordered = context.Users.OrderBy(x => x.Id);

        Assert.Equal(2, (await ordered.ElementAtAsync(1)).Id);
        Assert.Null(await ordered.ElementAtOrDefaultAsync(99));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ordered.ElementAtAsync(99));
    }
}
