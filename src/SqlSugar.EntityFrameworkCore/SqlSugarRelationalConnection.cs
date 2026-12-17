using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 把 Provider 的 SqlSugar 连接暴露为 EF 的 <see cref="IRelationalConnection" />，
/// 使 <c>Database.GetConnectionString()</c> / <c>Database.GetDbConnection()</c> 等关系型 Facade API 可用。
/// 事务委托给 <see cref="IDbContextTransactionManager" />（<c>SqlSugarTransactionManager</c>）；
/// 命令租借（<see cref="RentCommand" />）与替换底层连接在 SqlSugar 管线下不适用。
/// </summary>
internal sealed class SqlSugarRelationalConnection : IRelationalConnection
{
    private readonly IDbContextOptions _options;
    private readonly SqlSugarClientProvider _clientProvider;
    private readonly SqlSugarTransactionManager _transactionManager;

    /// <summary>构造。</summary>
    public SqlSugarRelationalConnection(
        ICurrentDbContext currentDbContext,
        IDbContextOptions options,
        SqlSugarClientProvider clientProvider,
        SqlSugarTransactionManager transactionManager)
    {
        Context = currentDbContext.Context;
        _options = options;
        _clientProvider = clientProvider;
        _transactionManager = transactionManager;
        ConnectionId = Guid.NewGuid();
    }

    private string ConfiguredConnectionString
        => (_options.FindExtension<SqlSugarOptionsExtension>()
            ?? throw new InvalidOperationException("DbContext 尚未配置 SqlSugar Provider，请先调用 UseSqlSugar(connectionString)。")).ConnectionString
           ?? string.Empty;

    /// <inheritdoc />
    /// <remarks>
    /// setter **明确报错**（不静默无效）：连接配置在 <c>SqlSugarClient</c> 创建时固定，
    /// 仅改这里不会影响任何后续命令——静默忽略比报错更危险。要换库请新建 DbContext / 重新调用 <c>UseSqlSugar</c>。
    /// </remarks>
    public string? ConnectionString
    {
        get => ConfiguredConnectionString;
        set => throw new NotSupportedException(
            "SqlSugar Provider 不支持在运行时改写连接串（SqlSugarClient 在创建时固定连接配置）；"
            + "请在 UseSqlSugar 时指定连接串，或新建 DbContext。");
    }

    /// <inheritdoc />
    [AllowNull]
    public DbConnection DbConnection
    {
        get => (DbConnection)_clientProvider.Client.Ado.Connection;
        set => throw new NotSupportedException("SqlSugar Provider 不支持替换底层 DbConnection。");
    }

    /// <inheritdoc />
    public void SetDbConnection(DbConnection? value, bool contextOwnsConnection)
    {
        if (value is null)
        {
            throw new NotSupportedException("SqlSugar Provider 不支持把底层连接置空。");
        }

        // 采用外部连接（与 ADO.NET 共用）：连接由调用方持有。
        _clientProvider.Client.Ado.Connection = value;
    }

    /// <inheritdoc />
    public DbContext Context { get; }

    /// <inheritdoc />
    public Guid ConnectionId { get; }

    /// <inheritdoc />
    public int? CommandTimeout { get; set; }

    /// <inheritdoc />
    public bool Open(bool errorsExpected = false)
    {
        _clientProvider.Client.Ado.Open();
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> OpenAsync(CancellationToken cancellationToken, bool errorsExpected = false)
    {
        await _clientProvider.Client.Ado.OpenAsync().ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public bool Close()
    {
        _clientProvider.Client.Ado.Close();
        return true;
    }

    /// <inheritdoc />
    public Task<bool> CloseAsync()
    {
        _clientProvider.Client.Ado.Close();
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public IRelationalCommand RentCommand()
        => throw new NotSupportedException("SqlSugar Provider 不通过 IRelationalConnection 生成命令。");

    /// <inheritdoc />
    public void ReturnCommand(IRelationalCommand command)
    {
    }

    /// <inheritdoc />
    public IDbContextTransaction? CurrentTransaction => _transactionManager.CurrentTransaction;

    /// <inheritdoc />
    public IDbContextTransaction BeginTransaction() => _transactionManager.BeginTransaction();

    /// <inheritdoc />
    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        => _transactionManager.BeginTransactionAsync(cancellationToken);

    /// <inheritdoc />
    public IDbContextTransaction BeginTransaction(IsolationLevel isolationLevel)
        => throw new NotSupportedException("SqlSugar Provider 暂不支持指定隔离级别的事务。");

    /// <inheritdoc />
    public Task<IDbContextTransaction> BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("SqlSugar Provider 暂不支持指定隔离级别的事务。");

    /// <inheritdoc />
    public void CommitTransaction() => _transactionManager.CommitTransaction();

    /// <inheritdoc />
    public Task CommitTransactionAsync(CancellationToken cancellationToken = default)
        => _transactionManager.CommitTransactionAsync(cancellationToken);

    /// <inheritdoc />
    public void RollbackTransaction() => _transactionManager.RollbackTransaction();

    /// <inheritdoc />
    public Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
        => _transactionManager.RollbackTransactionAsync(cancellationToken);

    /// <inheritdoc />
    public IDbContextTransaction? UseTransaction(DbTransaction? transaction)
        => _transactionManager.UseTransaction(transaction);

    /// <inheritdoc />
    public IDbContextTransaction? UseTransaction(DbTransaction? transaction, Guid transactionId)
        => _transactionManager.UseTransaction(transaction, transactionId);

    /// <inheritdoc />
    public Task<IDbContextTransaction?> UseTransactionAsync(DbTransaction? transaction, CancellationToken cancellationToken = default)
        => _transactionManager.UseTransactionAsync(transaction, cancellationToken);

    /// <inheritdoc />
    public Task<IDbContextTransaction?> UseTransactionAsync(DbTransaction? transaction, Guid transactionId, CancellationToken cancellationToken = default)
        => _transactionManager.UseTransactionAsync(transaction, transactionId, cancellationToken);

    /// <inheritdoc />
    public void ResetState() => _transactionManager.ResetState();

    /// <inheritdoc />
    public Task ResetStateAsync(CancellationToken cancellationToken = default)
        => _transactionManager.ResetStateAsync(cancellationToken);

    /// <inheritdoc />
    public void Dispose()
    {
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
