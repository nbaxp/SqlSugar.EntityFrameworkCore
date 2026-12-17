using System.Linq.Expressions;

using Microsoft.EntityFrameworkCore;

using SqlSugar.EntityFrameworkCore.Query.Internal;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 重写器闸门的**单元级**断言：不满足下推条件的形状必须“原样返回”（交给上层回退客户端求值），
/// 而不能产出会被 SqlSugar 解析错的结构。与端到端闸门用例互补：
/// 单元级断言“有没有改写”，端到端断言“回退后结果对不对”。
/// </summary>
public class SqlSugarSubqueryRewriterGateTests
{
    [Fact]
    public void 集合导航Any_内层无导航_会被改写()
    {
        using var context = CreateContext();
        Expression<Func<GateParent, bool>> predicate =
            parent => parent.Children.Any(child => child.Name == "c1");

        var rewritten = SqlSugarSubqueryRewriter.RewriteNavigationCollections(predicate, context);

        Assert.NotSame(predicate, rewritten);
        Assert.Contains("Subqueryable", rewritten.ToString());
    }

    [Fact]
    public void 集合导航Any_内层同一比较含两个导航_原样返回()
    {
        using var context = CreateContext();

        // child.Owner 与 child.Reviewer 是两个导航 → 单个嵌套 EXISTS 表达不了 → 必须原样返回
        Expression<Func<GateParent, bool>> predicate =
            parent => parent.Children.Any(child => child.Owner!.Id == child.Reviewer!.Id);

        var rewritten = SqlSugarSubqueryRewriter.RewriteNavigationCollections(predicate, context);

        Assert.Same(predicate, rewritten);
    }

    [Fact]
    public void 集合导航Any_源不是集合导航_原样返回()
    {
        using var context = CreateContext();

        // 源是 DbSet 成员访问（不属于“挂在参数上的集合导航”）→ 本重写器不处理
        Expression<Func<GateParent, bool>> predicate =
            parent => context.Children.Any(child => child.ParentId == parent.Id);

        var rewritten = SqlSugarSubqueryRewriter.RewriteNavigationCollections(predicate, context);

        Assert.Same(predicate, rewritten);
    }

    private static GateDbContext CreateContext()
        => new(new DbContextOptionsBuilder<GateDbContext>()
            .UseSqlSugar("Data Source=:memory:")
            .Options);
}
