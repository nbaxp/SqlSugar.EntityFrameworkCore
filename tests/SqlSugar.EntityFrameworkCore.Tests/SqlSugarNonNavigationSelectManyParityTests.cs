using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 非导航 <c>SelectMany</c>：我们走**客户端求值**、EFCore.Sqlite 走 <c>CROSS JOIN</c>/<c>JOIN</c>，
/// 但**结果一致**（交叉 = 4 行；相关 = 2 行）。
/// </summary>
public class SqlSugarNonNavigationSelectManyParityTests
{
    [Fact]
    public async Task 非导航SelectMany_交叉与相关_与EF一致()
    {
        var ef = await Run(useEf: true);
        var ours = await Run(useEf: false);

        Assert.Equal(ef, ours);
        Assert.Equal("交叉=4 | 相关=2", ours);
    }

    private static async Task<string> Run(bool useEf)
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-nnsmpar-{Guid.NewGuid():N}.db");
        try
        {
            var builder = new DbContextOptionsBuilder<NaviDbContext>();
            var options = (useEf
                ? builder.UseSqlite($"Data Source={databasePath}")
                : builder.UseSqlSugar($"Data Source={databasePath}")).Options;

            await using var context = new NaviDbContext(options);
            context.Database.EnsureCreated();
            context.Roles.AddRange(new NaviRole { Id = 1, Number = "admin" }, new NaviRole { Id = 2, Number = "viewer" });
            context.Users.AddRange(new NaviUser { Id = 1, Name = "u1" }, new NaviUser { Id = 2, Name = "u2" });
            await context.SaveChangesAsync();

            var cross = await context.Users.SelectMany(user => context.Roles).Select(x => x.Number).ToListAsync();
            var correlated = await context.Users
                .SelectMany(user => context.Roles.Where(role => role.Id == user.Id))
                .Select(x => x.Number)
                .ToListAsync();

            return $"交叉={cross.Count} | 相关={correlated.Count}";
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
