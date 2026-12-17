using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 独立 <c>DefaultIfEmpty()</c>（非 <c>join … into …</c> 形态）：SqlSugar 无法表达"空则补一行默认值"，
/// 由 Provider 整链客户端求值。与 EFCore.Sqlite 对照验证（空 / 非空）。
/// </summary>
public class SqlSugarDefaultIfEmptyTests
{
    [Fact]
    public async Task DefaultIfEmpty_与EF一致_实体与标量投影()
    {
        var ef = await Run(useEf: true);
        var ours = await Run(useEf: false);

        Assert.Equal(ef, ours);
        Assert.Equal("实体非空=2:[u1,u2] | 实体空=1:[null] | 标量空=1:[null]", ours);
    }

    private static async Task<string> Run(bool useEf)
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-die-{Guid.NewGuid():N}.db");
        try
        {
            var builder = new DbContextOptionsBuilder<NaviDbContext>();
            var options = (useEf
                ? builder.UseSqlite($"Data Source={databasePath}")
                : builder.UseSqlSugar($"Data Source={databasePath}")).Options;

            await using var context = new NaviDbContext(options);
            context.Database.EnsureCreated();
            context.Users.AddRange(new NaviUser { Name = "u1" }, new NaviUser { Name = "u2" });
            await context.SaveChangesAsync();

            var nonEmptyEntities = await context.Users.Where(user => user.Id > 0).OrderBy(user => user.Id).DefaultIfEmpty().ToListAsync();
            var emptyEntities = await context.Users.Where(user => user.Id < 0).DefaultIfEmpty().ToListAsync();
            var emptyScalars = await context.Users.Where(user => user.Id < 0).Select(user => user.Name).DefaultIfEmpty().ToListAsync();

            return $"实体非空={nonEmptyEntities.Count}:[{string.Join(",", nonEmptyEntities.Select(user => user?.Name ?? "null"))}]"
                   + $" | 实体空={emptyEntities.Count}:[{string.Join(",", emptyEntities.Select(user => user?.Name ?? "null"))}]"
                   + $" | 标量空={emptyScalars.Count}:[{string.Join(",", emptyScalars.Select(name => name ?? "null"))}]";
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
