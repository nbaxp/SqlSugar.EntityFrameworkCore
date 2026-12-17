using System.Linq.Expressions;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 终止运算符（First/FirstOrDefault/Single/SingleOrDefault/Count/LongCount/Any）。
/// </summary>
/// <param name="Method">终止运算符名称。</param>
/// <param name="Lambda">可选的谓词参数。</param>
/// <param name="Value">可选的附加值（如 <c>ElementAt</c> 的下标）。</param>
internal sealed record SqlSugarQueryTerminal(string Method, LambdaExpression? Lambda, object? Value = null);
