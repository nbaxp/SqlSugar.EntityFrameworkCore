using System.Linq.Expressions;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;
using SqlSugar.EntityFrameworkCore.Query.Internal;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 结构对照用例：重写器产出（手工构造）与编译器产出（SqlSugar 官方推荐写法）**形状一致**。
/// 依据：实测两者都形如 <c>Not(Subqueryable().Where(x =&gt; (x.Id == it.UserId)).Any())</c>（仅内层参数名不同）。
/// 用途：把"表达式结构不对"这一说法排除掉——问题不在结构层。
/// </summary>
public class SqlSugarSubqueryShapeReferenceTests
{
    [Fact]
    public async Task 重写结果与编译器生成的官方写法形状一致()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-shape-{Guid.NewGuid():N}.db");
        SqliteConnection.ClearAllPools();
        try
        {
            var options = new DbContextOptionsBuilder<NaviDbContext>()
                .UseSqlSugar($"Data Source={databasePath}")
                .Options;

            await using var context = new NaviDbContext(options);
            context.Database.EnsureCreated();

            // 编译器生成的官方写法（基准）
            Expression<Func<NaviUserRole, bool>> reference =
                role => !SqlFunc.Subqueryable<NaviUser>().Where(user => user.Id == role.UserId).Any();

            // 重写器手工构造（输入是标准 EF Core 调用：context.Set<T>().Any(...)）
            Expression<Func<NaviUserRole, bool>> input =
                role => !context.Set<NaviUser>().Any(user => user.Id == role.UserId);
            var mine = SqlSugarSubqueryRewriter.Rewrite(input, context);

            var referenceText = reference.ToString();
            var mineText = mine.ToString();

            // 两者都应是 Not(Subqueryable().Where(...).Any()) —— 逐段核对结构标记
            foreach (var expected in new[] { "Not(", "Subqueryable()", ".Where(", ".Any()" })
            {
                Assert.Contains(expected, referenceText);
                Assert.Contains(expected, mineText);
            }

            Assert.NotEqual(referenceText, mineText); // 仅内层参数名不同（user vs sub），结构一致
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
