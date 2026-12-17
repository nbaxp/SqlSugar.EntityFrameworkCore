using System.Linq.Expressions;

using Microsoft.EntityFrameworkCore.Metadata;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把谓词里“与带 EF 值转换器的属性比较”的常量/闭包值改写为转换后的 provider 值。
/// </summary>
/// <remarks>
/// 背景：写入侧对枚举走 <c>HasConversion&lt;string&gt;()</c>（存字符串）、对 <c>DateTime</c> 走 UTC 转换，
/// 但查询参数是**由 SqlSugar 按值的运行时类型定型**的——枚举常量会被定成整型参数，而列是 varchar。
/// SQLite/MySQL 会隐式强转，PostgreSQL 严格比较直接报
/// <c>42883 operator does not exist: character varying = integer</c>。
/// EF 的关系型管线对参数同样应用转换器，这里补齐这一层。
/// </remarks>
/// <remarks>
/// 为什么装箱到 <c>object</c>：枚举→字符串在表达式树里**没有合法转换**（无法构造 <c>Convert(member, string)</c>），
/// 但 <c>object</c> 之间有引用相等（<c>Equal</c>/<c>NotEqual</c> 合法），SqlSugar 解析时会剥掉 <c>Convert</c>
/// （<c>UnaryExpressionResolve</c> 下沉到操作数）还原成“列 = 参数”。关系运算符（<c>&lt;</c> 等）在 <c>object</c> 上无运算符，
/// 只在“属性 CLR 类型 == provider 类型”（如 DateTime→DateTime）时直接替换常量。
/// </remarks>
internal sealed class SqlSugarValueConversionRewriter(
    IReadOnlyList<ParameterExpression> parameters,
    IModel model) : ExpressionVisitor
{
    private static readonly HashSet<ExpressionType> ComparisonNodes =
    [
        ExpressionType.Equal, ExpressionType.NotEqual,
        ExpressionType.LessThan, ExpressionType.LessThanOrEqual,
        ExpressionType.GreaterThan, ExpressionType.GreaterThanOrEqual
    ];

    public static Expression Rewrite(Expression expression, IReadOnlyList<ParameterExpression> parameters, IModel model)
        => new SqlSugarValueConversionRewriter(parameters, model).Visit(expression)!;

    protected override Expression VisitBinary(BinaryExpression node)
    {
        if (ComparisonNodes.Contains(node.NodeType))
        {
            if (TryRewrite(node, propertyOnLeft: true) is { } leftRewritten)
            {
                return leftRewritten;
            }

            if (TryRewrite(node, propertyOnLeft: false) is { } rightRewritten)
            {
                return rightRewritten;
            }
        }

        return base.VisitBinary(node);
    }

    private Expression? TryRewrite(BinaryExpression node, bool propertyOnLeft)
    {
        var propertyOperand = propertyOnLeft ? node.Left : node.Right;
        var constantOperand = propertyOnLeft ? node.Right : node.Left;

        if (!TryGetConvertedProperty(Unwrap(propertyOperand), out var property)
            || Unwrap(constantOperand) is not ConstantExpression { Value: not null } constant)
        {
            return null;
        }

        var providerValue = SqlSugarValueConversion.ToProvider(property, constant.Value);
        if (providerValue is null)
        {
            return null;
        }

        var providerType = providerValue.GetType();

        if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual)
        {
            // 两侧装箱到 object：规避“枚举→字符串无合法转换”，SqlSugar 会剥掉 Convert 还原成 列 = 参数。
            var boxedProperty = Expression.Convert(propertyOperand, typeof(object));
            var boxedConstant = Expression.Convert(Expression.Constant(providerValue, providerType), typeof(object));
            return Expression.MakeBinary(
                node.NodeType,
                propertyOnLeft ? boxedProperty : boxedConstant,
                propertyOnLeft ? boxedConstant : boxedProperty);
        }

        // 关系运算符：object 无运算符，只有“常量与属性同型”（如 DateTime→DateTime）时直接替换常量。
        if (providerType == Unwrap(constantOperand).Type && providerType == Unwrap(propertyOperand).Type)
        {
            Expression replacement = constantOperand.Type == providerType
                ? Expression.Constant(providerValue, providerType)
                : Expression.Convert(Expression.Constant(providerValue, providerType), constantOperand.Type);
            return propertyOnLeft
                ? node.Update(propertyOperand, node.Conversion, replacement)
                : node.Update(replacement, node.Conversion, propertyOperand);
        }

        return null;
    }

    /// <summary>属性访问是否指向“带值转换器”的模型属性（成员链根须是查询参数）。</summary>
    private bool TryGetConvertedProperty(Expression expression, out IProperty property)
    {
        if (expression is MemberExpression { Expression: { } instance } member
            && IsQueryParameterRoot(instance)
            && model.FindEntityType(instance.Type)?.FindProperty(member.Member.Name) is { } found
            && SqlSugarValueConversion.HasConverter(found))
        {
            property = found;
            return true;
        }

        property = null!;
        return false;
    }

    private bool IsQueryParameterRoot(Expression expression)
    {
        while (expression is MemberExpression member)
        {
            expression = member.Expression!;
        }

        return Unwrap(expression) is ParameterExpression parameter && parameters.Contains(parameter);
    }

    private static Expression Unwrap(Expression expression)
        => expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary
            ? Unwrap(unary.Operand)
            : expression;
}
