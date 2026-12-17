using System.Security.Cryptography;
using System.Text;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 基于 SqlSugar CodeFirst / DbMaintenance 的数据库生命周期实现。
/// </summary>
internal sealed class SqlSugarDatabaseCreator : IDatabaseCreator
{
    private const string IndexNameAnnotation = "Relational:IndexName";

    private readonly ICurrentDbContext _currentDbContext;
    private readonly SqlSugarClientProvider _clientProvider;

    public SqlSugarDatabaseCreator(ICurrentDbContext currentDbContext, SqlSugarClientProvider clientProvider)
    {
        _currentDbContext = currentDbContext;
        _clientProvider = clientProvider;
    }

    /// <inheritdoc />
    public bool EnsureCreated()
    {
        var client = _clientProvider.Client;

        // 完全对齐 EF 的 EnsureCreated 契约：
        //   库不存在            → 建库 + 建表（true）
        //   库存在、但一张表都没有 → 建表（true）
        //   库存在且已有表       → 不动作（false；不做迁移/结构修复）
        if (!SqlSugarDialect.RequiresExplicitDatabaseCreation(client.CurrentConnectionConfig.DbType))
        {
            // SQLite：连接即建文件 → 只按“有没有表”决定是否建表
            if (HasAnyTable(client))
            {
                return false;
            }
        }
        else
        {
            CreateDatabase(client);

            if (HasAnyTable(client))
            {
                return false;
            }
        }

        CreateTables(client);
        return true;
    }

    /// <summary>
    /// 仅创建数据库本身（不含表），对齐 EF <c>IRelationalDatabaseCreator.Create</c> 契约。
    /// SQLite：打开连接即建文件；服务型库：显式建库（幂等）。
    /// </summary>
    public void CreateDatabase()
    {
        var client = _clientProvider.Client;
        if (!SqlSugarDialect.RequiresExplicitDatabaseCreation(client.CurrentConnectionConfig.DbType))
        {
            // SQLite：连接即自动建文件
            client.Ado.CheckConnection();
            return;
        }

        CreateDatabase(client);
    }

    /// <summary>按当前模型建表（不做“库里已有表就跳过”的判断），对齐 EF <c>IRelationalDatabaseCreator.CreateTables</c> 契约。</summary>
    public void CreateTables() => CreateTables(_clientProvider.Client);

    private static void CreateDatabase(SqlSugarClient client)
    {
        // MySQL/OceanBase：用我们的建库 SQL（utf8mb4）；其余库交给 SqlSugar 的 CreateDatabase（已幂等）。
        var dbType = client.CurrentConnectionConfig.DbType;
        var databaseName = client.Ado.Connection.Database;
        var createDatabaseSql = string.IsNullOrEmpty(databaseName)
            ? null
            : SqlSugarDialect.CreateDatabaseSql(dbType, SqlSugarDialect.QuoteIdentifier(databaseName, dbType));
        if (createDatabaseSql is not null)
        {
            // 先连到“不带库名”的服务器，确认库不存在再建（ConSqlSugar 的 CreateDatabase 同思路）。
            using var adminClient = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = SqlSugarDialect.StripDatabase(client.CurrentConnectionConfig.ConnectionString),
                DbType = dbType,
                IsAutoCloseConnection = true,
            });
            var exists = adminClient.Ado.GetInt(
                "SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = @p0",
                new SugarParameter("@p0", databaseName)) > 0;
            if (!exists)
            {
                adminClient.Ado.ExecuteCommand(createDatabaseSql);
            }
        }
        else
        {
            client.DbMaintenance.CreateDatabase();
        }
    }

    /// <summary>库里是否已有**任意**表（EF <c>HasTables</c> 语义：与当前模型无关）。</summary>
    private static bool HasAnyTable(SqlSugarClient client) => SqlSugarDialect.HasAnyTable(client);

    /// <summary>按模型建表（SQLite 内联 FK；其余 InitTables + ALTER），并补索引。</summary>
    private void CreateTables(SqlSugarClient client)
    {
        var entityTypes = GetEntityTypes();
        if (SqlSugarDialect.SupportsAlterTableAddForeignKey(client.CurrentConnectionConfig.DbType))
        {
            // 其它库：建表后 ALTER 补 FK（父表已存在，不依赖建表顺序）
            client.CodeFirst.InitTables(entityTypes);
            ApplyForeignKeysByAlter(client);
            ApplyColumnDefaultsByAlter(client);
        }
        else
        {
            // SQLite：不支持 ALTER ADD CONSTRAINT → 首次建表时把 FK 内联进 CREATE TABLE
            CreateTablesWithInlineForeignKeys(client);
        }

        CreateIndexes(client);
    }

    /// <inheritdoc />
    public Task<bool> EnsureCreatedAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(EnsureCreated());

    /// <inheritdoc />
    public bool EnsureDeleted()
    {
        var client = _clientProvider.Client;
        foreach (var entityType in GetEntityTypes())
        {
            var tableName = client.EntityMaintenance.GetTableName(entityType);
            if (client.DbMaintenance.IsAnyTable(tableName))
            {
                client.DbMaintenance.DropTable(tableName);
            }
        }

        return true;
    }

    /// <inheritdoc />
    public Task<bool> EnsureDeletedAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(EnsureDeleted());

    /// <inheritdoc />
    public bool CanConnect()
    {
        try
        {
            _clientProvider.Client.Ado.CheckConnection();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public Task<bool> CanConnectAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(CanConnect());

    private Type[] GetEntityTypes()
        => _currentDbContext.Context.Model.GetEntityTypes()
            .Select(entityType => entityType.ClrType)
            .Distinct()
            .ToArray();

    /// <summary>非 SQLite：建表后用 <c>ALTER TABLE ... ADD CONSTRAINT</c> 补外键（父表已存在，不依赖建表顺序）。</summary>
    private void ApplyForeignKeysByAlter(SqlSugarClient client)
    {
        var sqlBuilder = ((DbMaintenanceProvider)client.DbMaintenance).SqlBuilder;
        foreach (var entityType in _currentDbContext.Context.Model.GetEntityTypes())
        {
            var tableName = client.EntityMaintenance.GetTableName(entityType.ClrType);
            if (!client.DbMaintenance.IsAnyTable(tableName, false))
            {
                continue;
            }

            foreach (var clause in BuildForeignKeyClauses(client, entityType, tableName))
            {
                client.Ado.ExecuteCommand($"ALTER TABLE {sqlBuilder.GetTranslationTableName(tableName)} ADD {clause}");
            }
        }
    }

    /// <summary>
    /// 把“属性名 → 默认值字面量”换成“**物理列名** → 字面量”（建表 DDL 里可靠的只有物理列名）。
    /// </summary>
    internal Dictionary<string, string> ResolveColumnDefaults(SqlSugarClient client, Type clrType)
    {
        var propertyDefaults = _clientProvider.Mapping.GetColumnDefaults(clrType);
        if (propertyDefaults.Count == 0)
        {
            return [];
        }

        var columnNames = client.EntityMaintenance.GetEntityInfo(clrType).Columns
            .ToDictionary(column => column.PropertyName, column => column.DbColumnName);
        return propertyDefaults.ToDictionary(
            pair => columnNames.TryGetValue(pair.Key, out var name) ? name : pair.Key,
            pair => pair.Value,
            StringComparer.Ordinal);
    }

    /// <summary>非 SQLite：建表后逐列补 SQL 默认值（SqlSugar 建表 DDL 不写 DEFAULT；SQLite 走建表内联）。</summary>
    private void ApplyColumnDefaultsByAlter(SqlSugarClient client)
    {
        var dbType = client.CurrentConnectionConfig.DbType;
        var sqlBuilder = ((DbMaintenanceProvider)client.DbMaintenance).SqlBuilder;
        foreach (var entityType in _currentDbContext.Context.Model.GetEntityTypes())
        {
            var defaults = _clientProvider.Mapping.GetColumnDefaults(entityType.ClrType);
            if (defaults.Count == 0)
            {
                continue;
            }

            var tableName = client.EntityMaintenance.GetTableName(entityType.ClrType);
            if (!client.DbMaintenance.IsAnyTable(tableName, false))
            {
                continue;
            }

            var columnNames = client.EntityMaintenance.GetEntityInfo(entityType.ClrType).Columns
                .ToDictionary(column => column.PropertyName, column => column.DbColumnName);
            foreach (var (propertyName, literal) in defaults)
            {
                var columnName = columnNames.TryGetValue(propertyName, out var name) ? name : propertyName;
                client.Ado.ExecuteCommand(SqlSugarDialect.AddColumnDefaultSql(
                    dbType, sqlBuilder.GetTranslationTableName(tableName), sqlBuilder.GetTranslationColumnName(columnName), literal));
            }
        }
    }

    /// <summary>SQLite：不支持 ALTER ADD CONSTRAINT → 逐表生成“带 FK 的完整 CREATE TABLE”后执行（已存在的表不动）。</summary>
    private void CreateTablesWithInlineForeignKeys(SqlSugarClient client)
    {
        foreach (var entityType in _currentDbContext.Context.Model.GetEntityTypes())
        {
            if (entityType.HasSharedClrType)
            {
                throw new NotSupportedException($"SqlSugar Provider 不支持共享类型（跳过导航/多对多联接）实体建表：{entityType.ClrType}。请改用显式连接实体建模多对多。");
            }

            var tableName = client.EntityMaintenance.GetTableName(entityType.ClrType);
            if (client.DbMaintenance.IsAnyTable(tableName, false))
            {
                continue; // 已存在表：不重建、不改结构
            }

            var clauses = BuildForeignKeyClauses(client, entityType, tableName);
            var sql = SqlSugarDialect.BuildSqliteCreateTableSql(
                client, entityType.ClrType, clauses, ResolveColumnDefaults(client, entityType.ClrType));
            client.Ado.ExecuteCommand(sql);
        }
    }

    /// <summary>
    /// 按 EF 模型生成 FOREIGN KEY 子句；**不支持即显式报错**（影子外键 / Schema / SetNull 列不可空 / 未知 DeleteBehavior），不静默跳过。
    /// </summary>
    internal List<string> BuildForeignKeyClauses(SqlSugarClient client, IReadOnlyEntityType entityType, string tableName)
    {
        if (!string.IsNullOrEmpty(entityType.GetSchema()))
        {
            throw new NotSupportedException($"SqlSugar Provider 不支持 Schema：实体 {entityType.ClrType.Name}（Schema={entityType.GetSchema()}）。");
        }

        var foreignKeys = entityType.GetForeignKeys().ToList();
        if (foreignKeys.Count == 0)
        {
            return [];
        }

        var columnNames = client.EntityMaintenance.GetEntityInfo(entityType.ClrType).Columns
            .ToDictionary(column => column.PropertyName, column => column.DbColumnName);

        // 用 SqlSugar 自己的标识符翻译（与它建表一致：MySQL/SQLite 反引号、PG 转小写、SqlServer 方括号）。
        var sqlBuilder = ((DbMaintenanceProvider)client.DbMaintenance).SqlBuilder;

        var clauses = new List<string>();
        foreach (var foreignKey in foreignKeys)
        {
            if (foreignKey.Properties.Any(property => property.PropertyInfo is null))
            {
                // 影子外键（导航存在但无 CLR 外键属性）——常见 EF 写法；跳过约束生成（既有特性，查询侧对影子键另有明确报错）。
                continue;
            }

            if (!string.IsNullOrEmpty(foreignKey.PrincipalEntityType.GetSchema()))
            {
                throw new NotSupportedException($"SqlSugar Provider 不支持 Schema：主表 {foreignKey.PrincipalEntityType.ClrType.Name}（Schema={foreignKey.PrincipalEntityType.GetSchema()}）。");
            }

            var principalTable = client.EntityMaintenance.GetTableName(foreignKey.PrincipalEntityType.ClrType);
            var principalColumnNames = client.EntityMaintenance.GetEntityInfo(foreignKey.PrincipalEntityType.ClrType).Columns
                .ToDictionary(column => column.PropertyName, column => column.DbColumnName);

            var columns = foreignKey.Properties
                .Select(property => columnNames.TryGetValue(property.Name, out var name) ? name : property.Name)
                .ToArray();
            var principalColumns = foreignKey.PrincipalKey.Properties
                .Select(property => principalColumnNames.TryGetValue(property.Name, out var name) ? name : property.Name)
                .ToArray();
            if (columns.Length == 0 || columns.Length != principalColumns.Length)
            {
                throw new NotSupportedException($"外键列映射失败：{entityType.ClrType.Name} → {principalTable}。");
            }

            var constraintName = SqlSugarDialect.LimitIdentifier($"FK_{tableName}_{principalTable}_{string.Join('_', columns)}");
            var onDelete = MapDeleteBehavior(entityType, foreignKey, client.CurrentConnectionConfig.DbType);
            clauses.Add(
                $"CONSTRAINT {sqlBuilder.GetTranslationColumnName(constraintName)} FOREIGN KEY ({string.Join(", ", columns.Select(sqlBuilder.GetTranslationColumnName))})"
                + $" REFERENCES {sqlBuilder.GetTranslationTableName(principalTable)} ({string.Join(", ", principalColumns.Select(sqlBuilder.GetTranslationColumnName))}){onDelete}");
        }

        return clauses;
    }

    /// <summary>DeleteBehavior → 数据库级 ON DELETE 子句。Client* 不落库动作；SetNull 要求列可空；未知值显式报错。</summary>
    private static string MapDeleteBehavior(IReadOnlyEntityType entityType, IReadOnlyForeignKey foreignKey, global::SqlSugar.DbType dbType) => foreignKey.DeleteBehavior switch
    {
        DeleteBehavior.Cascade => " ON DELETE CASCADE",
        // Oracle 不支持 RESTRICT/NO ACTION（写了就报 ORA-02000 缺 CASCADE）——不写即是 NO ACTION 语义。
        DeleteBehavior.Restrict or DeleteBehavior.NoAction => dbType == global::SqlSugar.DbType.Oracle
            ? string.Empty
            : foreignKey.DeleteBehavior == DeleteBehavior.Restrict ? " ON DELETE RESTRICT" : " ON DELETE NO ACTION",
        DeleteBehavior.SetNull => foreignKey.Properties.Any(property => !property.IsNullable)
            ? throw new NotSupportedException($"SetNull 但外键列不可空：{entityType.ClrType.Name}.{string.Join(',', foreignKey.Properties.Select(property => property.Name))}。")
            : " ON DELETE SET NULL",
        DeleteBehavior.ClientCascade or DeleteBehavior.ClientSetNull or DeleteBehavior.ClientNoAction => string.Empty,
        _ => throw new NotSupportedException($"不支持的 DeleteBehavior：{foreignKey.DeleteBehavior}（{entityType.ClrType.Name}）。"),
    };

    /// <summary>
    /// 按 EF 模型的索引定义创建索引（SqlSugar CodeFirst 不会自行建索引）。
    /// 索引名优先取模型的 <c>Relational:IndexName</c> 注解，否则推导为 <c>IX_表_列...</c>；已存在则跳过。
    /// </summary>
    private void CreateIndexes(SqlSugarClient client)
    {
        var sqlBuilder = ((DbMaintenanceProvider)client.DbMaintenance).SqlBuilder;
        foreach (var entityType in _currentDbContext.Context.Model.GetEntityTypes())
        {
            var indexes = entityType.GetIndexes().ToList();
            if (indexes.Count == 0)
            {
                continue;
            }

            var tableName = client.EntityMaintenance.GetTableName(entityType.ClrType);
            if (!client.DbMaintenance.IsAnyTable(tableName, false))
            {
                continue; // 表不存在（如部分建表状态）→ 跳过其索引，不在 EnsureCreated 里补建
            }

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
                if (client.DbMaintenance.IsAnyIndex(indexName))
                {
                    continue;
                }

                // 用 SqlSugar 自己的标识符翻译（与建表一致；否则 PG 下大小写不匹配会报 relation 不存在）。
                // 保留字列（如 LocalizationResource 的 Key）也由 SqlBuilder 引用，不会出语法错。
                var uniqueKeyword = index.IsUnique ? "UNIQUE " : string.Empty;
                client.Ado.ExecuteCommand(
                    $"CREATE {uniqueKeyword}INDEX {sqlBuilder.GetTranslationColumnName(indexName)} ON {sqlBuilder.GetTranslationTableName(tableName)} ({string.Join(", ", columns.Select(sqlBuilder.GetTranslationColumnName))})");
            }
        }
    }
}
