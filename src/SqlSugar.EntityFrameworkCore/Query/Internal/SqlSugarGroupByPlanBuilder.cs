using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;

using Microsoft.EntityFrameworkCore;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把 <c>GroupBy(key).Select(g =&gt; ...)</c>（可再跟 OrderBy/Skip/Take）改写为可下推的 SQL GROUP BY：
/// <c>g.Key</c> 还原为键表达式，<c>g.Count()/Sum(...)/Min/Max/Average</c> 改写为 <c>SqlFunc.Aggregate*</c>，
/// 投影之后的排序按键改写回实体表达式（使之能在 GROUP BY 之后、SELECT 之前生效）。
/// 无法用 SQL 表达（返回分组本身、嵌套分组等）时返回 false，回退内存分组。
/// </summary>
internal static class SqlSugarGroupByPlanBuilder
{
    private static readonly MethodInfo[] SqlFuncAggregates = typeof(SqlFunc)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Where(method => method.Name is "AggregateCount" or "AggregateSum" or "AggregateMin" or "AggregateMax" or "AggregateAvg"
                         && method.IsGenericMethodDefinition
                         && method.GetParameters().Length == 1)
        .ToArray();

    /// <summary><c>SqlFunc.IIF&lt;T&gt;(bool, T, T)</c>——用于把 <c>g.Any(pred)</c> 表达为条件聚合。</summary>
    private static readonly MethodInfo IifMethod = typeof(SqlFunc)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .First(method => method.Name == "IIF"
                         && method.IsGenericMethodDefinition
                         && method.GetParameters().Length == 3);

    /// <summary>尝试构建下推计划。<paramref name="aboveSteps"/> 为 GroupBy 之上的步骤（含聚合投影）。</summary>
    public static bool TryBuild(
        DbContext context,
        LambdaExpression keySelector,
        IReadOnlyList<SqlSugarQueryStep> aboveSteps,
        [NotNullWhen(true)] out SqlSugarGroupByPlan? plan)
    {
        plan = null;

        LambdaExpression? projection = null;
        var whereSteps = new List<SqlSugarQueryStep>();
        var sortSteps = new List<SqlSugarQueryStep>();
        var tailSteps = new List<SqlSugarQueryStep>();

        foreach (var step in aboveSteps)
        {
            switch (step.Method)
            {
                case "Select" when projection is null && step.Lambda is not null:
                    projection = step.Lambda;
                    break;
                case "Where" when step.Lambda is not null && projection is null:
                    // GROUP BY 之后的 Where 等价于 SQL HAVING（只能引用键与聚合）
                    whereSteps.Add(step);
                    break;
                case "OrderBy" or "ThenBy" or "OrderByDescending" or "ThenByDescending":
                    sortSteps.Add(step);
                    break;
                case "Skip" or "Take" or "Distinct":
                    tailSteps.Add(step);
                    break;
                default:
                    return false;
            }
        }

        if (projection is null)
        {
            return false;
        }

        var keyParameter = keySelector.Parameters[0];
        var sourceType = keyParameter.Type;
        var sourceParameter = Expression.Parameter(sourceType, "it");
        var keyBody = Rebind(keySelector.Body, keyParameter, sourceParameter);

        // COUNT(*) 用主键列（非空）等价实现；无主键时退回键表达式
        var countTarget = ResolveCountTarget(context, sourceType, sourceParameter, keyBody);

        var rewriter = new AggregateRewriter(projection.Parameters[0], sourceParameter, keyBody, countTarget);
        if (!rewriter.TryRewrite(projection.Body, out var rewrittenBody)
            || !TryMapMembers(rewrittenBody, out var members))
        {
            return false;
        }

        var rewrittenSorts = new List<SqlSugarQueryStep>();
        foreach (var sortStep in sortSteps)
        {
            if (sortStep.Lambda is null
                || !TryRewriteSort(sortStep.Lambda, members, sourceParameter, out var rewrittenSort))
            {
                return false;
            }

            rewrittenSorts.Add(sortStep with { Lambda = rewrittenSort });
        }

        // GROUP BY 之后的 Where → HAVING（谓词同样经聚合改写器：g.Count()/g.Any(...)/g.Key …）
        var havings = new List<LambdaExpression>();
        foreach (var whereStep in whereSteps)
        {
            // 注意：Where 步骤的 lambda 参数与投影的**不是同一个实例**，必须重绑后再交给聚合改写器。
            var whereBody = Rebind(whereStep.Lambda!.Body, whereStep.Lambda.Parameters[0], projection.Parameters[0]);
            if (!rewriter.TryRewrite(whereBody, out var havingBody) || havingBody.Type != typeof(bool))
            {
                return false;
            }

            havings.Add(Expression.Lambda(
                typeof(Func<,>).MakeGenericType(sourceType, typeof(bool)),
                havingBody,
                sourceParameter));
        }

        plan = new SqlSugarGroupByPlan
        {
            KeySelector = Expression.Lambda(
                typeof(Func<,>).MakeGenericType(sourceType, typeof(object)),
                Expression.Convert(keyBody, typeof(object)),
                sourceParameter),
            Havings = havings,
            Projection = Expression.Lambda(
                typeof(Func<,>).MakeGenericType(sourceType, rewrittenBody.Type),
                rewrittenBody,
                sourceParameter),
            Sorts = rewrittenSorts,
            TailSteps = tailSteps
        };

        return true;
    }

    /// <summary>取投影的成员表达式映射（<c>new { X = ... }</c> / <c>new Dto { X = ... }</c>）。</summary>
    private static bool TryMapMembers(Expression body, out Dictionary<string, Expression> members)
    {
        members = new Dictionary<string, Expression>(StringComparer.Ordinal);

        switch (body)
        {
            case NewExpression { Members: not null } created:
                for (var i = 0; i < created.Members.Count; i++)
                {
                    members[created.Members[i].Name] = created.Arguments[i];
                }

                return members.Count > 0;
            case MemberInitExpression initialized:
                foreach (var binding in initialized.Bindings.OfType<MemberAssignment>())
                {
                    members[binding.Member.Name] = binding.Expression;
                }

                return members.Count > 0;
            default:
                return false;
        }
    }

    /// <summary>把 <c>row =&gt; row.X</c> 改写为对实体的排序表达式（<c>it =&gt; &lt;X 的表达式&gt;</c>）。</summary>
    private static bool TryRewriteSort(
        LambdaExpression sort,
        IReadOnlyDictionary<string, Expression> members,
        ParameterExpression sourceParameter,
        out LambdaExpression rewritten)
    {
        rewritten = sort;

        var parameter = sort.Parameters[0];
        var visitor = new MemberMapper(parameter, members);
        var body = visitor.Visit(sort.Body);
        if (body is null || !visitor.Succeeded || visitor.Found == 0)
        {
            return false;
        }

        rewritten = Expression.Lambda(
            typeof(Func<,>).MakeGenericType(sourceParameter.Type, typeof(object)),
            Expression.Convert(body, typeof(object)),
            sourceParameter);

        return true;
    }

    private static Expression ResolveCountTarget(DbContext context, Type sourceType, ParameterExpression sourceParameter, Expression keyBody)
    {
        var entityType = context.Model.FindEntityType(sourceType);
        var primaryKey = entityType?.FindPrimaryKey();
        if (primaryKey is { Properties.Count: 1 } && primaryKey.Properties[0].PropertyInfo is { } keyProperty)
        {
            return Expression.Property(sourceParameter, keyProperty);
        }

        return keyBody;
    }

    private static Expression Rebind(Expression body, ParameterExpression from, ParameterExpression to)
        => new ParameterRebinder([from], [to]).Visit(body)!;

    private static Expression Aggregate(string name, Expression value)
    {
        var method = SqlFuncAggregates.First(candidate => candidate.Name == name).MakeGenericMethod(value.Type);
        return Expression.Call(method, value);
    }

    /// <summary>把 <c>IGrouping</c> 的用法改写为聚合表达式；遇到不支持的用法返回 false。</summary>
    private sealed class AggregateRewriter(
        ParameterExpression groupingParameter,
        ParameterExpression sourceParameter,
        Expression keyBody,
        Expression countTarget) : ExpressionVisitor
    {
        private bool _supported = true;

        public bool TryRewrite(Expression body, out Expression rewritten)
        {
            _supported = true;
            rewritten = Visit(body)!;
            return _supported;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            // IGrouping 的方法有两种调用形态：实例（g.Count()）与静态扩展（Enumerable.Count(g)）
            var isStaticForm = node.Object is null && node.Arguments.Count > 0 && node.Arguments[0] == groupingParameter;
            var isInstanceForm = node.Object == groupingParameter;
            if (!isStaticForm && !isInstanceForm)
            {
                return base.VisitMethodCall(node);
            }

            var offset = isStaticForm ? 1 : 0;
            var argumentCount = node.Arguments.Count - offset;

            if (argumentCount == 0 && node.Method.Name is "Count" or "LongCount")
            {
                var count = Aggregate("AggregateCount", countTarget);
                return node.Method.Name == "LongCount" ? Expression.Convert(count, typeof(long)) : count;
            }

            if (argumentCount == 1
                && node.Method.Name is "Sum" or "Min" or "Max" or "Average"
                && node.Arguments[offset] is LambdaExpression selector)
            {
                var body = Rebind(selector.Body, selector.Parameters[0], sourceParameter);
                var name = node.Method.Name switch
                {
                    "Sum" => "AggregateSum",
                    "Min" => "AggregateMin",
                    "Max" => "AggregateMax",
                    _ => "AggregateAvg"
                };

                var aggregate = Aggregate(name, body);
                return name == "AggregateAvg" && aggregate.Type != node.Type
                    ? Expression.Convert(aggregate, node.Type)
                    : aggregate;
            }

            if (node.Method.Name == "Any" && argumentCount is 0 or 1)
            {
                // g.Any()：分组必然非空 → COUNT(主键) > 0
                // g.Any(pred)：任一元素满足 → SUM(CASE WHEN pred THEN 1 ELSE 0 END) > 0
                Expression hasAny;
                if (argumentCount == 0)
                {
                    hasAny = Aggregate("AggregateCount", countTarget);
                }
                else if (node.Arguments[offset] is LambdaExpression predicate && predicate.Body.Type == typeof(bool))
                {
                    var predicateBody = Rebind(predicate.Body, predicate.Parameters[0], sourceParameter);
                    var flagged = Expression.Call(
                        IifMethod.MakeGenericMethod(typeof(int)),
                        predicateBody,
                        Expression.Constant(1),
                        Expression.Constant(0));
                    hasAny = Aggregate("AggregateSum", flagged);
                }
                else
                {
                    _supported = false;
                    return node;
                }

                return Expression.GreaterThan(hasAny, Expression.Constant(0));
            }

            _supported = false;
            return node;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression == groupingParameter && node.Member.Name == "Key")
            {
                return keyBody;
            }

            if (node.Expression == groupingParameter)
            {
                _supported = false;
                return node;
            }

            return base.VisitMember(node);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (node == groupingParameter)
            {
                _supported = false;
            }

            return base.VisitParameter(node);
        }
    }

    /// <summary>把投影类型上的成员访问替换回实体表达式。</summary>
    private sealed class MemberMapper(ParameterExpression parameter, IReadOnlyDictionary<string, Expression> members) : ExpressionVisitor
    {
        public bool Succeeded { get; private set; } = true;

        public int Found { get; private set; }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Expression == parameter)
            {
                if (members.TryGetValue(node.Member.Name, out var mapped))
                {
                    Found++;
                    return mapped;
                }

                Succeeded = false;
                return node;
            }

            return base.VisitMember(node);
        }
    }
}
