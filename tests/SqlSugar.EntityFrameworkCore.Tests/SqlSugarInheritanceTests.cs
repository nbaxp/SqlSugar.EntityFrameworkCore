using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

// ===== 继承体系（用于验证 OfType 下钻的明确报错） =====

public class Animal
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

public class Dog : Animal
{
    public string Breed { get; set; } = string.Empty;
}

public class Cat : Animal
{
    public int Lives { get; set; }
}

public class AnimalDbContext(DbContextOptions<AnimalDbContext> options) : DbContext(options)
{
    public DbSet<Animal> Animals => Set<Animal>();

    public DbSet<Dog> Dogs => Set<Dog>();
}

/// <summary>
/// <c>OfType</c>：仅 <c>OfType&lt;根类型&gt;</c>（模型无派生类型）按**恒等**处理；
/// 下钻到派生类型需要 TPH 判别列（影子属性，无法映射）与按判别列逐行物化 CLR 类型——**未实现**，明确报错。
/// 注意：EF 模型**可以**含继承（官方 CompositeKey 模型即有继承且通过）——失败的是**依赖判别列**的能力。
/// </summary>
public class SqlSugarInheritanceTests
{
    [Fact]
    public async Task OfType_根类型_恒等可用()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-oftype-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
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
            }

            await using var ctx = new NaviDbContext(options);

            // OfType<根类型> 是恒等（模型无派生类型）
            var users = await ctx.Users.OfType<NaviUser>().OrderBy(user => user.Id).ToListAsync();
            Assert.Equal(["u1", "u2"], users.Select(user => user.Name));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    [Fact]
    public async Task OfType_派生类型_明确报NotSupportedException()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-oftype2-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<AnimalDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;
        try
        {
            using (var context = new AnimalDbContext(options))
            {
                context.Database.EnsureCreated();
            }

            await using var ctx = new AnimalDbContext(options);
            var exception = await Assert.ThrowsAsync<NotSupportedException>(
                () => ctx.Animals.OfType<Dog>().ToListAsync());
            Assert.Contains("OfType", exception.Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
