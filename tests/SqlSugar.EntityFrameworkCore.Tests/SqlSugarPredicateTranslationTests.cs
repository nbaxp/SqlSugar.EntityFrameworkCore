using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>谓词翻译：EF.Property 动态属性访问与集合 Contains（backend 的动态过滤写法）。</summary>
public class SqlSugarPredicateTranslationTests
{
    [Fact]
    public async Task EF_Property_按名称访问属性()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var users = await context.Users
            .Where(user => EF.Property<string>(user, nameof(TestUser.Name)) == "Tom")
            .OrderBy(user => user.Id)
            .ToListAsync();

        Assert.Equal([1, 3], users.Select(user => user.Id).ToArray());
    }

    [Fact]
    public async Task 集合_Contains_翻译为_IN()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var names = new List<string> { "Tom", "Nobody" };
        var users = await context.Users
            .Where(user => names.Contains(user.Name))
            .OrderBy(user => user.Id)
            .ToListAsync();

        Assert.Equal([1, 3], users.Select(user => user.Id).ToArray());
    }

    [Fact]
    public async Task 集合_Contains_与_EF_Property_组合()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var numbers = new List<string> { "Jerry" };
        var users = await context.Users
            .Where(user => numbers.Contains(EF.Property<string>(user, nameof(TestUser.Name))))
            .ToListAsync();

        var user = Assert.Single(users);
        Assert.Equal(2, user.Id);
    }
}
