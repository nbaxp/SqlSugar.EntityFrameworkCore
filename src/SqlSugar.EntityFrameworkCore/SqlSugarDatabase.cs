using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

using SqlSugar;
using SqlSugar.EntityFrameworkCore.Update;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// SqlSugar Provider 的 <see cref="Database" /> 实现：把 EF Core 的变更条目落到 SqlSugar。
/// </summary>
public sealed class SqlSugarDatabase : Database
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
            var affected = new SqlSugarUpdateExecutor(client, _clientProvider.DbType).SaveChanges(entries);
            if (useOwnTransaction)
            {
                client.Ado.CommitTran();
            }

            return affected;
        }
        catch (Exception)
        {
            if (useOwnTransaction && client.Ado.IsAnyTran())
            {
                client.Ado.RollbackTran();
            }

            throw;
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
            var affected = await new SqlSugarUpdateExecutor(client, _clientProvider.DbType)
                .SaveChangesAsync(entries, cancellationToken)
                .ConfigureAwait(false);

            if (useOwnTransaction)
            {
                await client.Ado.CommitTranAsync().ConfigureAwait(false);
            }

            return affected;
        }
        catch (Exception)
        {
            if (useOwnTransaction && client.Ado.IsAnyTran())
            {
                await client.Ado.RollbackTranAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <summary>
    /// 是否由 Provider 自行开事务：尊重 <see cref="DatabaseFacade.AutoTransactionBehavior" />
    /// （Never 不开；Always 总是开；默认 WhenNeeded 在条目数 &gt; 1 或单条 Added/Modified 因值转换需两条命令时开），已有环境事务则不重复开。
    /// </summary>
    private bool ShouldUseOwnTransaction(SqlSugarClient client, IList<IUpdateEntry> entries)
    {
        if (entries.Count == 0
            || client.Ado.IsAnyTran()
            || _currentDbContext.Context.Database.CurrentTransaction is not null)
        {
            return false;
        }

        return _currentDbContext.Context.Database.AutoTransactionBehavior switch
        {
            AutoTransactionBehavior.Never => false,
            AutoTransactionBehavior.Always => true,
            _ => HasMultipleCommands(client, entries)
        };
    }

    /// <summary>
    /// 默认策略不按条目数而按预计命令数判断：
    /// Added 条目会跟一条转换列补写 UPDATE；Modified 条目会拆成普通列 + 转换列两条 UPDATE。
    /// 半更新不可接受，必须包事务。
    /// </summary>
    private static bool HasMultipleCommands(SqlSugarClient client, IList<IUpdateEntry> entries)
    {
        if (entries.Count > 1)
        {
            return true;
        }

        foreach (var entry in entries)
        {
            var needsSecondCommand = entry.EntityState switch
            {
                EntityState.Added => SqlSugarUpdateExecutor.NeedsConvertedInsert(client, entry),
                EntityState.Modified => SqlSugarUpdateExecutor.NeedsConvertedUpdate(client, entry),
                _ => false
            };

            if (needsSecondCommand)
            {
                return true;
            }
        }

        return false;
    }
}
