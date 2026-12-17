using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 声明 SqlSugar 为 EF Core 的数据库提供程序。
/// </summary>
internal sealed class SqlSugarDatabaseProvider : IDatabaseProvider
{
    /// <inheritdoc />
    public string Name => "SqlSugar";

    /// <inheritdoc />
    public bool IsConfigured(IDbContextOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Extensions.OfType<SqlSugarOptionsExtension>().Any();
    }
}
