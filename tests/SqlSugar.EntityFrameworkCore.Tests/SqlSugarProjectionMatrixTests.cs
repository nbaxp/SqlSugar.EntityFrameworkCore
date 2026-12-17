using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 矩阵：**投影目标类型 × 后续/终止算子**。
/// 目标类型四类：匿名类型、record（无公共无参构造 → 走客户端兜底）、标量、命名类型（有公共无参构造）。
/// 另含已声明“不支持”的组合（投影之后再过滤/排序）的显式断言。
/// </summary>
public class SqlSugarProjectionMatrixTests
{
    [Fact]
    public async Task 匿名投影_与各算子组合()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ProjectionDbContext(options);

            var projected = context.Users.Select(user => new { user.Id, user.Name });

            Assert.Equal(2, projected.Count());
            Assert.True(projected.Any());
            Assert.Equal(2, projected.Distinct().Count());
            // 排序需在投影之前（投影后再 OrderBy 属已声明限制，见下方用例）
            Assert.Equal([1], context.Users.OrderBy(user => user.Id).Select(user => new { user.Id }).Skip(0).Take(1).Select(row => row.Id).ToList());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 记录投影_无公共无参构造_与各算子组合()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ProjectionDbContext(options);

            var projected = context.Users.Select(user => new ProjectedUser(user.Id, user.Name));

            Assert.Equal(2, projected.Count());
            Assert.True(projected.Any());
            Assert.Equal(
                [new ProjectedUser(1, "A"), new ProjectedUser(2, "B")],
                context.Users.OrderBy(user => user.Id).Select(user => new ProjectedUser(user.Id, user.Name)).ToList());
            Assert.Equal(2, projected.Distinct().Count());
            Assert.Equal(
                [new ProjectedUser(1, "A")],
                context.Users.OrderBy(user => user.Id).Select(user => new ProjectedUser(user.Id, user.Name)).Skip(0).Take(1).ToList());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 标量投影_与各算子组合()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ProjectionDbContext(options);

            var names = context.Users.Select(user => user.Name);

            Assert.Equal(2, names.Count());
            Assert.True(names.Any());
            Assert.Equal(["A", "B"], context.Users.OrderBy(user => user.Name).Select(user => user.Name).Distinct().ToList());
            Assert.Equal(["A"], context.Users.OrderBy(user => user.Name).Select(user => user.Name).Skip(0).Take(1).ToList());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task 命名类型投影_有公共无参构造_与各算子组合()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ProjectionDbContext(options);

            var projected = context.Users.Select(user => new ProjectionDto { Id = user.Id, Name = user.Name });

            Assert.Equal(2, projected.Count());
            Assert.True(projected.Any());
            Assert.Equal(
                [new ProjectionDto { Id = 1, Name = "A" }, new ProjectionDto { Id = 2, Name = "B" }],
                context.Users.OrderBy(user => user.Id).Select(user => new ProjectionDto { Id = user.Id, Name = user.Name }).ToList());
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    /// <summary>已声明不支持的组合：投影之后再过滤/排序（SqlSugar 会生成坏 SQL，故显式报错）。</summary>
    [Theory]
    [InlineData("where")]
    [InlineData("orderby")]
    public async Task 投影之后再过滤或排序_客户端兜底且结果正确(string kind)
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new ProjectionDbContext(options);

            // 种子：1="A"、2="B"。EF 支持该形状，故不能再报错——改为整链客户端求值。
            var projected = context.Users.Select(user => user.Name);
            if (kind == "where")
            {
                Assert.Equal(["A"], projected.Where(name => name == "A").ToList());
            }
            else
            {
                Assert.Equal(["A", "B"], projected.OrderBy(name => name).ToList());
            }
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<ProjectionDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-projmatrix-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ProjectionDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new ProjectionDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={databasePath}",
            DbType = global::SqlSugar.DbType.Sqlite,
            IsAutoCloseConnection = true
        });
        client.Ado.ExecuteCommand("INSERT INTO proj_users (Id, Name, Secret) VALUES (1, 'A', 's1')");
        client.Ado.ExecuteCommand("INSERT INTO proj_users (Id, Name, Secret) VALUES (2, 'B', 's2')");

        return (databasePath, options);
    }

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}

/// <summary>有公共无参构造的命名投影类型。</summary>
public class ProjectionDto
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public override bool Equals(object? obj)
        => obj is ProjectionDto other && other.Id == Id && other.Name == Name;

    public override int GetHashCode() => HashCode.Combine(Id, Name);
}
