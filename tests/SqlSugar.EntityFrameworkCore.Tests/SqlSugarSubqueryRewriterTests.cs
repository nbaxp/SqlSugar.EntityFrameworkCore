using System.Linq.Expressions;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar.EntityFrameworkCore.Query.Internal;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 直接单测子查询重写器（不经过引擎），用于隔离“重写器没命中”与“接线没生效”两类问题。
/// </summary>
public class SqlSugarSubqueryRewriterTests
{
    [Fact]
    public async Task 重写器_把Any改成Subqueryable()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-rewriter-{Guid.NewGuid():N}.db");
        SqliteConnection.ClearAllPools();
        try
        {
            var options = new DbContextOptionsBuilder<NaviDbContext>()
                .UseSqlSugar($"Data Source={databasePath}")
                .Options;

            await using var context = new NaviDbContext(options);
            context.Database.EnsureCreated();

            Expression<Func<NaviUser, bool>> predicate =
                user => context.UserRoles.Any(role => role.UserId == user.Id);

            var rewritten = SqlSugarSubqueryRewriter.Rewrite(predicate, context);

            Assert.NotSame(predicate, rewritten);
            Assert.Contains("Subqueryable", rewritten.ToString());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    [Fact]
    public async Task 重写器_源为Set方法调用_也能重写()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-rewriter2-{Guid.NewGuid():N}.db");
        SqliteConnection.ClearAllPools();
        try
        {
            var options = new DbContextOptionsBuilder<NaviDbContext>()
                .UseSqlSugar($"Data Source={databasePath}")
                .Options;

            await using var context = new NaviDbContext(options);
            context.Database.EnsureCreated();

            // 与 backend 清理服务同形：源是 context.Set<T>() + IgnoreQueryFilters()
            Expression<Func<NaviUserRole, bool>> predicate =
                role => !context.Set<NaviUser>().IgnoreQueryFilters().Any(user => user.Id == role.UserId);

            var rewritten = SqlSugarSubqueryRewriter.Rewrite(predicate, context);

            Assert.NotSame(predicate, rewritten);
            Assert.Contains("Subqueryable", rewritten.ToString());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    [Fact]
    public async Task 重写器_经过引擎后处理仍保留Subqueryable()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-rewriter3-{Guid.NewGuid():N}.db");
        SqliteConnection.ClearAllPools();
        try
        {
            var options = new DbContextOptionsBuilder<NaviDbContext>()
                .UseSqlSugar($"Data Source={databasePath}")
                .Options;

            await using var context = new NaviDbContext(options);
            context.Database.EnsureCreated();

            Expression<Func<NaviUserRole, bool>> predicate =
                role => !context.Set<NaviUser>().IgnoreQueryFilters().Any(user => user.Id == role.UserId);

            var rewritten = SqlSugarSubqueryRewriter.Rewrite(predicate, context);
            Assert.Contains("Subqueryable", rewritten.ToString());

            // 复现引擎的后处理三步（ToTypedPredicate / TypedLambda 同款）
            var replacement = Expression.Parameter(typeof(NaviUserRole), "it");
            var body = new ParameterRebinder([rewritten.Parameters[0]], [replacement]).Visit(rewritten.Body)!;
            var afterRebind = body.ToString();
            body = EfPropertyRewriter.Rewrite(body);
            var afterEfProperty = body.ToString();
            body = SqlSugarExpressionEvaluator.Evaluate(body, replacement);
            var afterEvaluate = body.ToString();

            Assert.True(
                afterEvaluate.Contains("Subqueryable"),
                $"Subqueryable 在后处理中被破坏：\n afterRebind={afterRebind}\n afterEfProperty={afterEfProperty}\n afterEvaluate={afterEvaluate}");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
