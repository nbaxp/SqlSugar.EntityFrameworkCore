using System.Data;
using System.Data.Common;

using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// <see cref="IRelationalCommand" /> 的实现：直接把原始 SQL 交给 SqlSugar <c>Ado</c> 执行。
/// 供 <c>Database.ExecuteSqlRaw</c> / <c>ExecuteSqlInterpolated</c> 使用（EF 在执行前会把
/// <c>{0}</c>/<c>{1}</c> 占位符交给 <see cref="IRelationalCommand" /> 自行绑定）。
/// </summary>
internal sealed class SqlSugarRelationalCommand : IRelationalCommand
{
    private readonly SqlSugarClientProvider _clientProvider;
    private readonly string _sql;
    private readonly object?[] _parameters;

    /// <summary>构造。</summary>
    public SqlSugarRelationalCommand(SqlSugarClientProvider clientProvider, string sql, object?[] parameters)
    {
        _clientProvider = clientProvider;
        _sql = sql;
        _parameters = parameters;
    }

    /// <inheritdoc />
    public int ExecuteNonQuery(RelationalCommandParameterObject parameterObject)
        => _clientProvider.Client.Ado.ExecuteCommand(Bind(), ToSugarParameters());

    /// <inheritdoc />
    public async Task<int> ExecuteNonQueryAsync(RelationalCommandParameterObject parameterObject, CancellationToken cancellationToken = default)
        => await _clientProvider.Client.Ado.ExecuteCommandAsync(Bind(), ToSugarParameters()).ConfigureAwait(false);

    /// <inheritdoc />
    public object? ExecuteScalar(RelationalCommandParameterObject parameterObject)
        => _clientProvider.Client.Ado.GetScalar(Bind(), ToSugarParameters());

    /// <inheritdoc />
    public async Task<object?> ExecuteScalarAsync(RelationalCommandParameterObject parameterObject, CancellationToken cancellationToken = default)
        => await _clientProvider.Client.Ado.GetScalarAsync(Bind(), ToSugarParameters()).ConfigureAwait(false);

    /// <inheritdoc />
    public RelationalDataReader ExecuteReader(RelationalCommandParameterObject parameterObject)
        => throw new NotSupportedException(
            "SqlSugar Provider 的 IRelationalCommand 实现仅供 ExecuteSqlRaw/ExecuteSqlInterpolated 使用，不支持 ExecuteReader。");

    /// <inheritdoc />
    public Task<RelationalDataReader> ExecuteReaderAsync(RelationalCommandParameterObject parameterObject, CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            "SqlSugar Provider 的 IRelationalCommand 实现仅供 ExecuteSqlRaw/ExecuteSqlInterpolated 使用，不支持 ExecuteReader。");

    /// <inheritdoc />
    public string CommandText => Bind();

    /// <inheritdoc />
    public string LogCommandText => CommandText;

    /// <inheritdoc />
    public IReadOnlyList<IRelationalParameter> Parameters => [];

    /// <inheritdoc />
    public DbCommand CreateDbCommand(RelationalCommandParameterObject parameterObject, Guid commandId, DbCommandMethod commandMethod)
        => throw new NotSupportedException(
            "SqlSugar Provider 的 IRelationalCommand 实现仅供 ExecuteSqlRaw/ExecuteSqlInterpolated 使用，不支持 CreateDbCommand。");

    /// <inheritdoc />
    public void PopulateFrom(IRelationalCommandTemplate commandTemplate)
    {
    }

    /// <summary>把 EF 的 <c>{0}</c>/<c>{1}</c> 位置占位符绑定为 SqlSugar 的 <c>@p0</c>/<c>@p1</c>。</summary>
    private string Bind()
    {
        var sql = _sql;
        for (var index = 0; index < _parameters.Length; index++)
        {
            sql = sql.Replace("{" + index + "}", $"@p{index}");
        }

        return sql;
    }

    private SugarParameter[] ToSugarParameters()
        => _parameters.Select((value, index) => new SugarParameter($"@p{index}", value ?? DBNull.Value)).ToArray();
}
