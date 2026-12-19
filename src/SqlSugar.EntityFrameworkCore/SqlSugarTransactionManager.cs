using System.Data;
using System.Data.Common;

using Microsoft.EntityFrameworkCore.Storage;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// SqlSugar Provider 的事务管理器：把 EF Core 事务映射到 SqlSugar Ado 事务，
/// 并支持**接管外部事务**（<c>Database.UseTransaction</c>，与 ADO.NET 共用事务）。
/// </summary>
public sealed class SqlSugarTransactionManager : IRelationalTransactionManager
{
    private readonly SqlSugarClientProvider _clientProvider;
    private SqlSugarDbContextTransaction? _currentTransaction;

    /// <summary>构造。</summary>
    public SqlSugarTransactionManager(SqlSugarClientProvider clientProvider) => _clientProvider = clientProvider;

    /// <inheritdoc />
    public IDbContextTransaction? CurrentTransaction => _currentTransaction;

    /// <inheritdoc />
    public IDbContextTransaction BeginTransaction()
    {
        EnsureNoActiveTransaction();
        var client = _clientProvider.Client;
        var useSqlStatements = SqlSugarDialect.RequiresSqlTransactionStatements(_clientProvider.DbType);
        if (useSqlStatements)
        {
            client.Ado.ExecuteCommand("BEGIN");
        }
        else
        {
            client.Ado.BeginTran();
        }

        return _currentTransaction = new SqlSugarDbContextTransaction(client, useSqlStatements, () => _currentTransaction = null);
    }

    /// <inheritdoc />
    public async Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        EnsureNoActiveTransaction();
        var client = _clientProvider.Client;
        var useSqlStatements = SqlSugarDialect.RequiresSqlTransactionStatements(_clientProvider.DbType);
        if (useSqlStatements)
        {
            await client.Ado.ExecuteCommandAsync("BEGIN").ConfigureAwait(false);
        }
        else
        {
            await client.Ado.BeginTranAsync().ConfigureAwait(false);
        }

        return _currentTransaction = new SqlSugarDbContextTransaction(client, useSqlStatements, () => _currentTransaction = null);
    }

    /// <inheritdoc />
    public IDbContextTransaction BeginTransaction(IsolationLevel isolationLevel)
        => throw new NotSupportedException("SqlSugar Provider 暂不支持指定隔离级别的事务。");

    /// <inheritdoc />
    public Task<IDbContextTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("SqlSugar Provider 暂不支持指定隔离级别的事务。");

    /// <inheritdoc />
    public IDbContextTransaction? UseTransaction(DbTransaction? transaction)
        => UseTransaction(transaction, Guid.NewGuid());

    /// <inheritdoc />
    public IDbContextTransaction? UseTransaction(DbTransaction? transaction, Guid transactionId)
    {
        if (transaction is null)
        {
            return null;
        }

        EnsureNoActiveTransaction();
        var client = _clientProvider.Client;

        // 让 SqlSugar 采用外部事务（不 commit/rollback，由调用方负责）。
        client.Ado.Transaction = transaction;
        return _currentTransaction = new SqlSugarDbContextTransaction(client, transaction, transactionId, () => _currentTransaction = null);
    }

    /// <inheritdoc />
    public Task<IDbContextTransaction?> UseTransactionAsync(DbTransaction? transaction, CancellationToken cancellationToken = default)
        => Task.FromResult(UseTransaction(transaction));

    /// <inheritdoc />
    public Task<IDbContextTransaction?> UseTransactionAsync(DbTransaction? transaction, Guid transactionId, CancellationToken cancellationToken = default)
        => Task.FromResult(UseTransaction(transaction, transactionId));

    /// <inheritdoc />
    public void CommitTransaction() => _currentTransaction?.Commit();

    /// <inheritdoc />
    public Task CommitTransactionAsync(CancellationToken cancellationToken = default)
        => _currentTransaction?.CommitAsync(cancellationToken) ?? Task.CompletedTask;

    /// <inheritdoc />
    public void RollbackTransaction() => _currentTransaction?.Rollback();

    /// <inheritdoc />
    public Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
        => _currentTransaction?.RollbackAsync(cancellationToken) ?? Task.CompletedTask;

    /// <inheritdoc />
    public void ResetState() => _currentTransaction?.Dispose();

    /// <inheritdoc />
    public async Task ResetStateAsync(CancellationToken cancellationToken = default)
    {
        if (_currentTransaction is not null)
        {
            await _currentTransaction.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void EnsureNoActiveTransaction()
    {
        if (_currentTransaction is not null)
        {
            throw new InvalidOperationException("当前 DbContext 已存在活动事务，SqlSugar Provider 不支持嵌套事务。");
        }
    }
}
