using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

using SqlSugar;
using SqlSugar.EntityFrameworkCore.Update;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// SqlSugar Provider 的 <see cref="Database" /> 实现：把 EF Core 的变更条目落到 SqlSugar。
/// </summary>
internal sealed class SqlSugarDatabase : Database
{
    private readonly SqlSugarClientProvider _clientProvider;
    private readonly ICurrentDbContext _currentDbContext;

    public SqlSugarDatabase(DatabaseDependencies dependencies, SqlSugarClientProvider clientProvider, ICurrentDbContext currentDbContext)
        : base(dependencies)
    {
        _clientProvider = clientProvider;
        _currentDbContext = currentDbContext;
    }

    /// <inheritdoc />
    public override int SaveChanges(IList<IUpdateEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var client = _clientProvider.Client;
        var useOwnTransaction = ShouldUseOwnTransaction(client, entries);
        if (useOwnTransaction)
        {
            client.Ado.BeginTran();
        }

        try
        {
            var affected = new SqlSugarUpdateExecutor(client).SaveChanges(entries);
            if (useOwnTransaction)
            {
                client.Ado.CommitTran();
            }

            return affected;
        }
        catch (Exception exception)
        {
            if (useOwnTransaction && client.Ado.IsAnyTran())
            {
                client.Ado.RollbackTran();
            }

            // 对齐 EF Core 契约：SaveChanges 失败统一抛 DbUpdateException（底层异常保留为 InnerException）。
            throw exception is DbUpdateException
                ? exception
                : new DbUpdateException($"保存更改失败：{exception.Message}", exception);
        }
    }

    /// <inheritdoc />
    public override async Task<int> SaveChangesAsync(IList<IUpdateEntry> entries, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var client = _clientProvider.Client;
        var useOwnTransaction = ShouldUseOwnTransaction(client, entries);
        if (useOwnTransaction)
        {
            await client.Ado.BeginTranAsync().ConfigureAwait(false);
        }

        try
        {
            var affected = await new SqlSugarUpdateExecutor(client)
                .SaveChangesAsync(entries, cancellationToken)
                .ConfigureAwait(false);

            if (useOwnTransaction)
            {
                await client.Ado.CommitTranAsync().ConfigureAwait(false);
            }

            return affected;
        }
        catch (Exception exception)
        {
            if (useOwnTransaction && client.Ado.IsAnyTran())
            {
                await client.Ado.RollbackTranAsync().ConfigureAwait(false);
            }

            // 对齐 EF Core 契约：SaveChangesAsync 失败统一抛 DbUpdateException（底层异常保留为 InnerException）。
            throw exception is DbUpdateException
                ? exception
                : new DbUpdateException($"保存更改失败：{exception.Message}", exception);
        }
    }

    /// <summary>
    /// 是否由 Provider 自行开事务：尊重 <see cref="DatabaseFacade.AutoTransactionBehavior" />
    /// （Never 不开；Always 总是开；默认 WhenNeeded 在多条变更时开），已有环境事务则不重复开。
    /// </summary>
    private bool ShouldUseOwnTransaction(SqlSugarClient client, IList<IUpdateEntry> entries)
    {
        if (entries.Count == 0 || client.Ado.IsAnyTran())
        {
            return false;
        }

        return _currentDbContext.Context.Database.AutoTransactionBehavior switch
        {
            AutoTransactionBehavior.Never => false,
            AutoTransactionBehavior.Always => true,
            _ => entries.Count > 1
        };
    }
}
