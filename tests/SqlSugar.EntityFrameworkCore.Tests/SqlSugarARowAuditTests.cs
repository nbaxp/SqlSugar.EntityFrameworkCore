using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// A 行审计（2026-10-09）：<c>Intersect</c> / <c>Except</c> 在 Provider 上**确实**抛明确异常
/// （真缺口 A；SqlSugar 无原生运算符，见 README 已搁置）。
/// （另：显式加载实测**可用**，见 <c>SqlSugarExplicitLoadingTests</c>；非导航 SelectMany 也已支持。）
/// </summary>
public class SqlSugarARowAuditTests
{
    [Fact]
    public async Task Intersect与Except_明确报错()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-audit-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<NaviDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;
        try
        {
            await using var context = new NaviDbContext(options);
            context.Database.EnsureCreated();

            var intersect = Assert.ThrowsAsync<NotSupportedException>(
                () => context.Users.Select(user => user.Name).Intersect(context.Users.Select(user => user.Name)).ToListAsync());
            Assert.Contains("Intersect", (await intersect).Message);

            var except = Assert.ThrowsAsync<NotSupportedException>(
                () => context.Users.Select(user => user.Name).Except(context.Users.Select(user => user.Name)).ToListAsync());
            Assert.Contains("Except", (await except).Message);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
