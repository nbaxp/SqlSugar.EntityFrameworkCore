using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// <see cref="IRawSqlCommandBuilder" /> 实现：为 <c>Database.ExecuteSqlRaw</c> / <c>ExecuteSqlInterpolated</c>
/// 构建由 SqlSugar <c>Ado</c> 执行的命令（见 <see cref="SqlSugarRelationalCommand" />）。
/// </summary>
internal sealed class SqlSugarRawSqlCommandBuilder : IRawSqlCommandBuilder
{
    private readonly SqlSugarClientProvider _clientProvider;

    /// <summary>构造。</summary>
    public SqlSugarRawSqlCommandBuilder(SqlSugarClientProvider clientProvider) => _clientProvider = clientProvider;

    /// <inheritdoc />
    public IRelationalCommand Build(string sql) => new SqlSugarRelationalCommand(_clientProvider, sql, []);

    /// <inheritdoc />
    public RawSqlCommand Build(string sql, IEnumerable<object?> parameters)
    {
        var values = parameters.ToArray();
        return new RawSqlCommand(new SqlSugarRelationalCommand(_clientProvider, sql, values), ToDictionary(values));
    }

    /// <inheritdoc />
    public RawSqlCommand Build(string sql, IEnumerable<object?> parameters, IModel model)
        => Build(sql, parameters);

    private static IReadOnlyDictionary<string, object?> ToDictionary(object?[] values)
    {
        var dictionary = new Dictionary<string, object?>(values.Length);
        for (var index = 0; index < values.Length; index++)
        {
            dictionary[$"@p{index}"] = values[index];
        }

        return dictionary;
    }
}
