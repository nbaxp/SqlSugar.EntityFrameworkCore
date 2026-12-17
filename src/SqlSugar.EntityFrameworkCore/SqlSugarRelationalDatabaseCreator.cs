using System.IO;
using System.Reflection;
using System.Text;

using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 关系型 <see cref="IRelationalDatabaseCreator" />：为 <c>Database.GenerateCreateScript()</c> 提供建表脚本；
/// 生命周期方法（Exists/Create/Delete/…）委托给 <see cref="SqlSugarDatabaseCreator" />。
/// </summary>
/// <remarks>
/// SqlSugar 没有公开的“建表脚本”API（<c>CodeFirstProvider.GetCreateTableString</c> 是空桩；
/// 真正的 DDL 在 <c>CodeFirstProvider.EntityColumnToDbColumn</c> 与 <c>DbMaintenanceProvider.GetCreateTableSql</c>
/// 这两个 protected 方法里）。这里用反射桥接这两个内部方法以复用 SqlSugar 自己的类型映射与 DDL 模板——
/// 与 Provider 其它地方使用 EF 内部 API（<c>IQueryCompiler</c>）是同一取舍：可访问但不保证跨版本兼容，
/// 故对反射失败给出明确异常。
/// </remarks>
internal sealed class SqlSugarRelationalDatabaseCreator : IRelationalDatabaseCreator
{
    private const string IndexNameAnnotation = "Relational:IndexName";

    private readonly ICurrentDbContext _currentDbContext;
    private readonly SqlSugarClientProvider _clientProvider;
    private readonly SqlSugarDatabaseCreator _databaseCreator;

    /// <summary>构造。</summary>
    public SqlSugarRelationalDatabaseCreator(
        ICurrentDbContext currentDbContext,
        SqlSugarClientProvider clientProvider,
        SqlSugarDatabaseCreator databaseCreator)
    {
        _currentDbContext = currentDbContext;
        _clientProvider = clientProvider;
        _databaseCreator = databaseCreator;
    }

    /// <inheritdoc />
    public bool EnsureCreated() => _databaseCreator.EnsureCreated();

    /// <inheritdoc />
    public Task<bool> EnsureCreatedAsync(CancellationToken cancellationToken = default)
        => _databaseCreator.EnsureCreatedAsync(cancellationToken);

    /// <inheritdoc />
    public bool EnsureDeleted() => _databaseCreator.EnsureDeleted();

    /// <inheritdoc />
    public Task<bool> EnsureDeletedAsync(CancellationToken cancellationToken = default)
        => _databaseCreator.EnsureDeletedAsync(cancellationToken);

    /// <inheritdoc />
    public bool CanConnect() => _databaseCreator.CanConnect();

    /// <inheritdoc />
    public Task<bool> CanConnectAsync(CancellationToken cancellationToken = default)
        => _databaseCreator.CanConnectAsync(cancellationToken);

    /// <inheritdoc />
    public bool Exists()
    {
        var client = _clientProvider.Client;

        // SQLite：连接即建文件 → 以“文件是否存在”为准（内存库视为已存在），
        // 对齐 EF SqliteDatabaseCreator.Exists 契约（而非“能否连接”）。
        if (!SqlSugarDialect.RequiresExplicitDatabaseCreation(client.CurrentConnectionConfig.DbType))
        {
            var dataSource = SqlSugarDialect.TryGetSqliteDataSource(client.CurrentConnectionConfig.ConnectionString);
            if (string.IsNullOrEmpty(dataSource)
                || dataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase)
                || dataSource.Contains("mode=memory", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return File.Exists(dataSource);
        }

        // 服务型库：能连上即视为库存在（连到不存在的库会失败）。
        try
        {
            client.Ado.CheckConnection();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Exists());

    /// <inheritdoc />
    public bool HasTables()
    {
        var client = _clientProvider.Client;
        return GetEntityTypes().Any(type => client.DbMaintenance.IsAnyTable(client.EntityMaintenance.GetTableName(type), false));
    }

    /// <inheritdoc />
    public Task<bool> HasTablesAsync(CancellationToken cancellationToken = default) => Task.FromResult(HasTables());

    /// <inheritdoc />
    public void Create() => _databaseCreator.CreateDatabase();

    /// <inheritdoc />
    public Task CreateAsync(CancellationToken cancellationToken = default)
    {
        _databaseCreator.CreateDatabase();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void CreateTables() => _databaseCreator.CreateTables();

    /// <inheritdoc />
    public Task CreateTablesAsync(CancellationToken cancellationToken = default)
    {
        _databaseCreator.CreateTables();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Delete() => _databaseCreator.EnsureDeleted();

    /// <inheritdoc />
    public Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        _databaseCreator.EnsureDeleted();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public string GenerateCreateScript()
    {
        var client = _clientProvider.Client;
        // SQLite 不支持 ALTER TABLE ADD CONSTRAINT → 外键必须内联进 CREATE TABLE；
        // 其余库与 EnsureCreated 一致：建表后 ALTER TABLE ... ADD CONSTRAINT（父表先建好，不依赖建表顺序）。
        var isSqlite = client.CurrentConnectionConfig.DbType == global::SqlSugar.DbType.Sqlite;
        var sqlBuilder = ((global::SqlSugar.DbMaintenanceProvider)client.DbMaintenance).SqlBuilder;
        var script = new StringBuilder();

        foreach (var entityType in _currentDbContext.Context.Model.GetEntityTypes())
        {
            var tableName = client.EntityMaintenance.GetTableName(entityType.ClrType);
            var clauses = isSqlite ? _databaseCreator.BuildForeignKeyClauses(client, entityType, tableName) : [];
            script.AppendLine(SqlSugarDialect.BuildCreateTableSql(
                client, entityType.ClrType, clauses, _databaseCreator.ResolveColumnDefaults(client, entityType.ClrType)) + ";");
        }

        if (!isSqlite)
        {
            foreach (var entityType in _currentDbContext.Context.Model.GetEntityTypes())
            {
                var tableName = client.EntityMaintenance.GetTableName(entityType.ClrType);
                foreach (var clause in _databaseCreator.BuildForeignKeyClauses(client, entityType, tableName))
                {
                    script.AppendLine($"ALTER TABLE {sqlBuilder.GetTranslationTableName(tableName)} ADD {clause};");
                }
            }
        }

        // SqlSugar CodeFirst 不建索引：与 EnsureCreated 一致地补出索引 DDL（标识符经 SqlBuilder 翻译）。
        foreach (var entityType in _currentDbContext.Context.Model.GetEntityTypes())
        {
            var indexes = entityType.GetIndexes().ToList();
            if (indexes.Count == 0)
            {
                continue;
            }

            var tableName = client.EntityMaintenance.GetTableName(entityType.ClrType);
            var columnNames = client.EntityMaintenance
                .GetEntityInfo(entityType.ClrType)
                .Columns
                .ToDictionary(column => column.PropertyName, column => column.DbColumnName);

            foreach (var index in indexes)
            {
                // 影子属性无法映射为列，跳过该索引
                if (index.Properties.Any(property => property.PropertyInfo is null))
                {
                    continue;
                }

                var columns = index.Properties
                    .Select(property => columnNames.TryGetValue(property.Name, out var name) ? name : property.Name)
                    .ToArray();
                if (columns.Length == 0)
                {
                    continue;
                }

                var indexName = index.FindAnnotation(IndexNameAnnotation)?.Value as string
                                ?? $"IX_{tableName}_{string.Join('_', columns)}";
                indexName = SqlSugarDialect.LimitIdentifier(indexName);
                script.AppendLine(
                    $"CREATE {(index.IsUnique ? "UNIQUE " : string.Empty)}INDEX {sqlBuilder.GetTranslationColumnName(indexName)}"
                    + $" ON {sqlBuilder.GetTranslationTableName(tableName)}"
                    + $" ({string.Join(", ", columns.Select(sqlBuilder.GetTranslationColumnName))});");
            }
        }

        return script.ToString();
    }

    private Type[] GetEntityTypes()
        => _currentDbContext.Context.Model.GetEntityTypes()
            .Select(entityType => entityType.ClrType)
            .Distinct()
            .ToArray();
}
