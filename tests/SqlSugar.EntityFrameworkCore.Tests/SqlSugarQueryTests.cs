using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>SqlSugar EF Core Provider 第一阶段（LINQ 查询最小闭环）行为验证。</summary>
public class SqlSugarQueryTests
{
    [Fact]
    public async Task Where_OrderBy_Select_投影返回正确结果()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var users = await context.Users
            .Where(x => x.Name == "Tom")
            .OrderBy(x => x.Id)
            .Select(x => new TestUserDto { Id = x.Id, Name = x.Name })
            .ToListAsync();

        Assert.Equal(1, users[0].Id);
        Assert.Equal(3, users[1].Id);
        Assert.All(users, u => Assert.Equal("Tom", u.Name));
    }

    [Fact]
    public async Task 闭包变量被折叠为常量()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var name = "Jerry";
        var minAge = 21;

        var users = await context.Users
            .Where(x => x.Name == name && x.Age > minAge)
            .ToListAsync();

        var user = Assert.Single(users);
        Assert.Equal(2, user.Id);
    }

    [Fact]
    public async Task 终止运算符行为与_EF_Core_一致()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        Assert.Equal(3, await context.Users.CountAsync());
        Assert.Equal(2, await context.Users.CountAsync(x => x.Name == "Tom"));
        Assert.True(await context.Users.AnyAsync(x => x.Name == "Jerry"));
        Assert.False(await context.Users.AnyAsync(x => x.Name == "Nobody"));

        var first = await context.Users.OrderBy(x => x.Id).FirstAsync();
        Assert.Equal(1, first.Id);

        var single = await context.Users.SingleOrDefaultAsync(x => x.Id == 2);
        Assert.NotNull(single);
        Assert.Equal("Jerry", single.Name);

        Assert.Null(await context.Users.FirstOrDefaultAsync(x => x.Id == 99));
    }

    [Fact]
    public async Task 分页与降序排序生效()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var page = await context.Users
            .OrderByDescending(x => x.Age)
            .Skip(1)
            .Take(1)
            .ToListAsync();

        var user = Assert.Single(page);
        Assert.Equal(2, user.Id);
    }

    [Fact]
    public async Task 匿名类型投影生效()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var rows = await context.Users
            .Where(x => x.Age > 21)
            .OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.Name })
            .ToListAsync();

        Assert.Equal(2, rows.Count);
        Assert.Equal("Jerry", rows[0].Name);
        Assert.Equal(3, rows[1].Id);
    }

    [Fact]
    public async Task 同步查询路径生效()
    {
        using var database = new SqlSugarTestDatabase();
        using var context = database.CreateContext();

        var users = context.Users
            .Where(x => x.Id > 1)
            .OrderBy(x => x.Id)
            .ToList();

        Assert.Equal(new[] { 2, 3 }, users.Select(u => u.Id));
        Assert.Equal(3, context.Users.Count());
    }

    [Fact]
    public async Task 异步流查询生效()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var names = new List<string>();
        await foreach (var name in context.Users
                           .Where(x => x.Name == "Tom")
                           .OrderBy(x => x.Id)
                           .Select(x => x.Name)
                           .AsAsyncEnumerable())
        {
            names.Add(name);
        }

        Assert.Equal(2, names.Count);
        Assert.All(names, n => Assert.Equal("Tom", n));
    }

    [Fact]
    public void EnsureCreated_基于_EF_模型建表并可查询()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-tests-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<TestDbContext>()
                .UseSqlSugar($"Data Source={databasePath}")
                .Options;

            using (var context = new TestDbContext(options))
            {
                Assert.True(context.Database.EnsureCreated());

                using var seeder = new SqlSugarClient(new ConnectionConfig
                {
                    ConnectionString = $"Data Source={databasePath}",
                    DbType = DbType.Sqlite,
                    IsAutoCloseConnection = true
                });
                seeder.Insertable(new TestUser { Id = 7, Name = "Ada", Age = 36 }).ExecuteCommand();

                var user = context.Users.SingleOrDefault(x => x.Id == 7);
                Assert.NotNull(user);
                Assert.Equal("Ada", user.Name);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    [Fact]
    public async Task Join_内连接_客户端求值可用()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var query = from user in context.Users
                    join other in context.Users on user.Id equals other.Id
                    select user.Id;

        var ids = await query.ToListAsync();

        Assert.Equal(await context.Users.CountAsync(), ids.Count);
        Assert.Equal(await context.Users.Select(user => user.Id).ToListAsync(), ids.OrderBy(id => id));
    }

    [Fact]
    public async Task 未实现的运算符抛出明确异常()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        // Reverse 是未实现的查询运算符 → 明确报错（实体继承/OfType 另见 SqlSugarInheritanceTests）
        var query = context.Users.Reverse();

        var exception = await Assert.ThrowsAsync<NotSupportedException>(() => query.ToListAsync());
        Assert.Contains("Reverse", exception.Message);
    }

    [Fact]
    public async Task AsSplitQuery_当作忽略标记_结果不变()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var expected = await context.Users.OrderBy(user => user.Id).Select(user => user.Id).ToListAsync();
        var actual = await context.Users.AsSplitQuery().OrderBy(user => user.Id).Select(user => user.Id).ToListAsync();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task 内存终止子_ToArray_ToHashSet_ToDictionary()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        // EF 的这些终止子建在 provider 原语之上（ToArrayAsync→ToListAsync；ToHashSetAsync→AsAsyncEnumerable），
        // 因此不进表达式树，本 Provider 天然支持。
        var names = await context.Users.OrderBy(user => user.Id).Select(user => user.Name).ToListAsync();

        var array = await context.Users.OrderBy(user => user.Id).Select(user => user.Name).ToArrayAsync();
        Assert.Equal(names, array);

        var set = await context.Users.Select(user => user.Name).ToHashSetAsync();
        Assert.Equal(names.ToHashSet().Count, set.Count);

        var dictionary = await context.Users.ToDictionaryAsync(user => user.Id, user => user.Name);
        Assert.Equal(names.Count, dictionary.Count);
        Assert.All(names, name => Assert.Contains(dictionary.Values, value => value == name));

        // 同步版本（Enumerable 扩展，同样只是枚举查询）
        Assert.Equal(names.Count, context.Users.Select(user => user.Name).ToArray().Length);
        Assert.Equal(names.Count, context.Users.ToDictionary(user => user.Id).Count);
        Assert.Equal(names.ToHashSet().Count, context.Users.Select(user => user.Name).ToHashSet().Count);
    }

    [Fact]
    public async Task Cast到父类型_返回按目标类型重建的列表()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        // 镜像 backend：投影成匿名类型后 Cast<object>()（供 List<object> 收集表达式使用）
        var rows = await context.Users
            .OrderBy(user => user.Id)
            .Select(user => new { user.Name })
            .Cast<object>()
            .ToListAsync();

        Assert.Equal(await context.Users.CountAsync(), rows.Count);
        Assert.IsType<List<object>>(rows);
        Assert.All(rows, row => Assert.NotNull(row.GetType().GetProperty("Name")));
    }
}
