using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.Extensions.Logging;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Query.Internal;

/// <summary>
/// 把 EF Core 的查询表达式转交给 SqlSugar 执行。
/// EF Core 负责 LINQ API 与表达式树，SqlSugar 负责 SQL 生成与数据库执行。
/// </summary>
internal sealed class SqlSugarQueryCompiler : IQueryCompiler
{
    private static readonly MethodInfo ExecuteTaskMethod = typeof(SqlSugarQueryCompiler)
        .GetMethod(nameof(ExecuteTaskCore), BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo AsAsyncEnumerableMethod = typeof(SqlSugarQueryCompiler)
        .GetMethod(nameof(AsAsyncEnumerableCore), BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly MethodInfo ExecuteMethod = typeof(SqlSugarQueryCompiler)
        .GetMethod(nameof(Execute), BindingFlags.Instance | BindingFlags.Public)!;

    private static readonly MethodInfo ExecuteAsyncMethod = typeof(SqlSugarQueryCompiler)
        .GetMethod(nameof(ExecuteAsync), BindingFlags.Instance | BindingFlags.Public)!;

    private readonly SqlSugarClientProvider _clientProvider;
    private readonly ICurrentDbContext _currentDbContext;

    public SqlSugarQueryCompiler(SqlSugarClientProvider clientProvider, ICurrentDbContext currentDbContext)
    {
        _clientProvider = clientProvider;
        _currentDbContext = currentDbContext;
    }

    /// <inheritdoc />
    public TResult Execute<TResult>(Expression query)
    {
        try
        {
            var result = SqlSugarQueryEngine.Execute(_clientProvider.Client, query, _currentDbContext.Context);
            return (TResult)ReshapeResult(result, typeof(TResult))!;
        }
        catch (Exception exception)
        {
            LogQueryFailure(exception, query);
            throw;
        }
    }

    /// <summary>
    /// 查询失败时把异常（含查询表达式）落到宿主日志——否则宿主中间件可能只回 500 而不记录异常，排障时看不到。
    /// 日志本身失败绝不能影响原异常。
    /// </summary>
    private void LogQueryFailure(Exception exception, Expression query)
    {
        try
        {
            _currentDbContext.Context.GetService<ILoggerFactory>()
                .CreateLogger("SqlSugar.EntityFrameworkCore.Database.Command")
                .LogError(
                    exception,
                    "SqlSugar Provider 查询失败：{Message}；查询表达式：{Query}",
                    exception.Message,
                    query.ToString());
        }
        catch
        {
            // 忽略日志失败。
        }
    }

    /// <summary>
    /// 边界整形：把物化结果转成调用方请求的类型。
    /// 必要原因：泛型不变性——例如链上有冗余 <c>Cast&lt;T&gt;</c> 时，SQL 元素类型可能是投影类型（甚至标量），
    /// 而调用方按 <c>IEnumerable&lt;T&gt;</c> 使用，直接转型会失败。
    /// </summary>
    internal static object? ReshapeResult(object? result, Type requestedType)
    {
        if (result is null or string || requestedType.IsInstanceOfType(result))
        {
            return result;
        }

        if (result is not IEnumerable source)
        {
            return result;
        }

        if (requestedType.IsArray)
        {
            var elementType = requestedType.GetElementType()!;
            var items = source.Cast<object?>().ToList();
            var array = Array.CreateInstance(elementType, items.Count);
            for (var index = 0; index < items.Count; index++)
            {
                array.SetValue(items[index], index);
            }

            return array;
        }

        if (requestedType.IsGenericType && requestedType.GetGenericTypeDefinition() == typeof(List<>))
        {
            var elementType = requestedType.GetGenericArguments()[0];
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType))!;
            foreach (var item in source)
            {
                list.Add(item);
            }

            return list;
        }

        return result;
    }

    /// <inheritdoc />
    public TResult ExecuteAsync<TResult>(Expression query, CancellationToken cancellationToken = default)
    {
        var resultType = typeof(TResult);

        try
        {
            if (resultType.IsGenericType && resultType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var elementType = resultType.GetGenericArguments()[0];
                return (TResult)ExecuteTaskMethod.MakeGenericMethod(elementType).Invoke(this, [query, cancellationToken])!;
            }

            var asyncEnumerableType = resultType.IsGenericType && resultType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>)
                ? resultType
                : resultType.GetInterfaces().FirstOrDefault(IsAsyncEnumerable);

            if (asyncEnumerableType is not null)
            {
                var elementType = asyncEnumerableType.GetGenericArguments()[0];
                return (TResult)AsAsyncEnumerableMethod.MakeGenericMethod(elementType).Invoke(this, [query])!;
            }
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            // 反射调用会把业务异常包成 TargetInvocationException，这里还原为原始异常。
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
        }

        return Execute<TResult>(query);
    }

    /// <inheritdoc />
    /// <remarks>
    /// 本 Provider 在 <c>IQueryCompiler</c> 处接管的是**运行时构建的表达式**；编译查询的表达式来自已编译委托
    /// （含未绑定的 DbContext/参数引用，如 <c>ctx.Users</c>），本 Provider 无法识别其查询根。
    /// 这里显式报错（而不是让它在内部某处以误导性错误失败）。
    /// </remarks>
    public Func<QueryContext, TResult> CreateCompiledQuery<TResult>(Expression query)
        => throw new NotSupportedException(CompiledQueryMessage);

    /// <inheritdoc />
    public Func<QueryContext, TResult> CreateCompiledAsyncQuery<TResult>(Expression query)
        => throw new NotSupportedException(CompiledQueryMessage);

    /// <inheritdoc />
    public Expression<Func<QueryContext, TResult>> PrecompileQuery<TResult>(Expression query, bool async)
        => throw new NotSupportedException(CompiledQueryMessage);

    internal const string CompiledQueryMessage =
        "SqlSugar Provider 暂不支持 EF.CompileQuery / EF.CompileAsyncQuery（编译查询）：其表达式来自已编译委托，含未绑定的 DbContext/参数引用，无法识别查询根。请改用普通 LINQ 查询。";

    private async Task<TResult> ExecuteTaskCore<TResult>(Expression query, CancellationToken cancellationToken)
    {
        try
        {
            var result = await SqlSugarQueryEngine.ExecuteAsync(_clientProvider.Client, query, cancellationToken, _currentDbContext.Context).ConfigureAwait(false);
            return (TResult)ReshapeResult(result, typeof(TResult))!;
        }
        catch (Exception exception)
        {
            LogQueryFailure(exception, query);
            throw;
        }
    }

    private IAsyncEnumerable<TResult> AsAsyncEnumerableCore<TResult>(Expression query)
    {
        try
        {
            return SqlSugarQueryEngine.AsAsyncEnumerable<TResult>(_clientProvider.Client, query, _currentDbContext.Context);
        }
        catch (Exception exception)
        {
            LogQueryFailure(exception, query);
            throw;
        }
    }

    private static bool IsAsyncEnumerable(Type type)
        => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>);
}
