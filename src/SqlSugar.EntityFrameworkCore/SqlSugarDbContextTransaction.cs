using System.Data.Common;

using Microsoft.EntityFrameworkCore.Storage;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 基于 SqlSugar Ado 事务的 <see cref="IDbContextTransaction" /> 实现。
/// <list type="bullet">
/// <item>Provider 自身开启的事务：Dispose 未提交时隐式回滚（对齐 EF Core 语义）。</item>
/// <item><b>接管的外部事务</b>（<c>Database.UseTransaction</c>）：Commit/Rollback 不生效——
/// 事务由调用方负责提交/回滚，这里只在结束时**解除绑定**。</item>
/// </list>
/// </summary>
public sealed class SqlSugarDbContextTransaction : IDbContextTransaction
{
    private readonly SqlSugarClient _client;
    private readonly DbTransaction? _externalTransaction;
    private readonly bool _useSqlStatements;
    private readonly Action _onCompleted;
    private bool _completed;

    /// <summary>Provider 自身开启的事务。</summary>
    public SqlSugarDbContextTransaction(SqlSugarClient client, bool useSqlStatements, Action onCompleted)
    {
        _client = client;
        _useSqlStatements = useSqlStatements;
        _onCompleted = onCompleted;
        TransactionId = Guid.NewGuid();
    }

    /// <summary>接管的外部事务（由调用方负责提交/回滚）。</summary>
    public SqlSugarDbContextTransaction(SqlSugarClient client, DbTransaction externalTransaction, Guid transactionId, Action onCompleted)
    {
        _client = client;
        _externalTransaction = externalTransaction;
        _onCompleted = onCompleted;
        TransactionId = transactionId;
    }

    /// <inheritdoc />
    public Guid TransactionId { get; }

    /// <inheritdoc />
    public void Commit()
    {
        if (_completed)
        {
            return;
        }

        try
        {
            if (_externalTransaction is null)
            {
                if (_useSqlStatements)
                {
                    _client.Ado.ExecuteCommand("COMMIT");
                }
                else
                {
                    _client.Ado.CommitTran();
                }
            }
        }
        finally
        {
            Complete();
        }
    }

    /// <inheritdoc />
    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_completed)
        {
            return;
        }

        try
        {
            if (_externalTransaction is null)
            {
                if (_useSqlStatements)
                {
                    await _client.Ado.ExecuteCommandAsync("COMMIT").ConfigureAwait(false);
                }
                else
                {
                    await _client.Ado.CommitTranAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Complete();
        }
    }

    /// <inheritdoc />
    public void Rollback()
    {
        if (_completed)
        {
            return;
        }

        try
        {
            if (_externalTransaction is null)
            {
                if (_useSqlStatements)
                {
                    _client.Ado.ExecuteCommand("ROLLBACK");
                }
                else if (_client.Ado.IsAnyTran())
                {
                    _client.Ado.RollbackTran();
                }
            }
        }
        finally
        {
            Complete();
        }
    }

    /// <inheritdoc />
    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (_completed)
        {
            return;
        }

        try
        {
            if (_externalTransaction is null)
            {
                if (_useSqlStatements)
                {
                    await _client.Ado.ExecuteCommandAsync("ROLLBACK").ConfigureAwait(false);
                }
                else if (_client.Ado.IsAnyTran())
                {
                    await _client.Ado.RollbackTranAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Complete();
        }
    }

    /// <inheritdoc />
    public void Dispose() => Rollback();

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await RollbackAsync().ConfigureAwait(false);

    private void Complete()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;

        // 外部事务：仅解除绑定（不提交/回滚，由调用方处理）。
        if (_externalTransaction is not null && ReferenceEquals(_client.Ado.Transaction, _externalTransaction))
        {
            _client.Ado.Transaction = null;
        }

        _onCompleted();
    }
}
