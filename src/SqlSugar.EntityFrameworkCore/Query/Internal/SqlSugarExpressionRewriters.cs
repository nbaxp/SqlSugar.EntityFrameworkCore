using System.Linq.Expressions;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 表达式改写小工具集（供投影交换、Join“反融合”等复用）。
/// </summary>
internal static class SqlSugarExpressionRewriters
{
    /// <summary>把某个参数替换为任意表达式。</summary>
    public static Expression Substitute(Expression body, ParameterExpression from, Expression to)
        => new ParameterSubstituter(from, to).Visit(body)!;

    /// <summary>折叠“匿名类型 / 成员初始化”上的成员访问：<c>new { X = expr }.X</c> → <c>expr</c>。</summary>
    public static Expression FoldAnonymousMembers(Expression body)
        => new AnonymousMemberFolder().Visit(body)!;

    internal sealed class ParameterSubstituter(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
            => ReferenceEquals(node, from) ? to : base.Visit(node);
    }

    internal sealed class AnonymousMemberFolder : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            var visited = base.VisitMember(node);
            if (visited is not MemberExpression { Expression: { } owner } member)
            {
                return visited;
            }

            switch (owner)
            {
                case NewExpression { Members: { } members } created:
                    for (var index = 0; index < members.Count; index++)
                    {
                        if (members[index].Name == member.Member.Name)
                        {
                            return Visit(created.Arguments[index])!;
                        }
                    }

                    break;
                case MemberInitExpression initialized:
                    foreach (var binding in initialized.Bindings)
                    {
                        if (binding is MemberAssignment { Member.Name: var name } assignment && name == member.Member.Name)
                        {
                            return Visit(assignment.Expression)!;
                        }
                    }

                    break;
            }

            return visited;
        }
    }
}
