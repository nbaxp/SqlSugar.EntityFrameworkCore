using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Reflection;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 把 EF Core 模型的元数据应用到 SqlSugar：表名、列名、主键与自增标识，
/// 使 <c>ToTable</c> / <c>HasColumnName</c> 与 <see cref="TableAttribute" /> / <see cref="ColumnAttribute" /> 生效，
/// 并让 SqlSugar 建表/写入时正确识别主键与自增列。
/// 优先级：模型注解（配置 API） &gt; CLR 特性 &gt; 命名约定。
/// </summary>
internal sealed class SqlSugarModelMapping
{
    private const string TableNameAnnotation = "Relational:TableName";
    private const string ColumnNameAnnotation = "Relational:ColumnName";
    private const string ColumnTypeAnnotation = "Relational:ColumnType";

    /// <summary>精度/刻度注解名（EF 10 为 <c>Precision</c>/<c>Scale</c>；兼容旧的 <c>Relational:</c> 前缀）。</summary>
    private static readonly string[] PrecisionAnnotations = ["Precision", "Relational:Precision"];

    private static readonly string[] ScaleAnnotations = ["Scale", "Relational:Scale"];

    /// <summary>可作为数据库自增列的整型。</summary>
    private static readonly HashSet<Type> IdentityTypes =
    [
        typeof(int), typeof(long), typeof(short), typeof(byte),
        typeof(sbyte), typeof(uint), typeof(ulong), typeof(ushort)
    ];

    private readonly Dictionary<Type, string> _tableNames = [];
    private readonly Dictionary<string, string> _columnNames = [];
    private readonly HashSet<string> _primaryKeys = [];
    private readonly HashSet<string> _identities = [];
    private readonly Dictionary<string, bool> _nullables = [];
    private readonly Dictionary<string, int> _lengths = [];
    private readonly Dictionary<string, string> _columnTypes = [];
    private global::SqlSugar.DbType _dbType = global::SqlSugar.DbType.Sqlite;
    private readonly HashSet<string> _navigations = [];

    /// <summary>
    /// EF 模型中“不是列”的 CLR 属性（含导航属性与 <c>[NotMapped]</c> / <c>Ignore()</c> 的属性）。
    /// SqlSugar 的 CodeFirst 按 CLR 属性建列，不忽略这些属性会多建列，导致插入时 NOT NULL 约束失败
    /// （实测：backend 的 <c>User.Password</c> 标了 <c>[NotMapped]</c>，却仍被建为 NOT NULL 列）。
    /// </summary>
    private readonly HashSet<string> _unmapped = [];

    private SqlSugarModelMapping()
    {
    }

    /// <summary>从 EF Core 模型构建映射。</summary>
    public static SqlSugarModelMapping Create(IModel model, global::SqlSugar.DbType dbType = global::SqlSugar.DbType.Sqlite)
    {
        ArgumentNullException.ThrowIfNull(model);

        // EF 的 JSON 列（OwnsOne/OwnsMany + ToJson）：SqlSugar 不识别——会把 owned 类型当**独立表**建、
        // 主表没有 JSON 列，且读回默认值（**静默错误**）。故此处**明确报错**（不静默）。
        if (model.GetEntityTypes().FirstOrDefault(entityType => entityType.IsMappedToJson()) is { } jsonType)
        {
            throw new NotSupportedException(
                $"SqlSugar Provider 暂不支持 JSON 列（{jsonType.ClrType.Name} 映射为 JSON）：请改用普通列或显式关联实体建模。");
        }

        var mapping = new SqlSugarModelMapping { _dbType = dbType };
        foreach (var entityType in model.GetEntityTypes())
        {
            var tableName = ResolveTableName(entityType);
            mapping._tableNames[entityType.ClrType] = tableName;

            var primaryKey = entityType.FindPrimaryKey();
            if (primaryKey is not null)
            {
                foreach (var keyProperty in primaryKey.Properties)
                {
                    mapping.AddKey(mapping._primaryKeys, entityType, tableName, keyProperty.Name);
                }
            }

            // 导航属性（引用/集合/跳过导航）不是列，必须显式忽略，
            // 否则 SqlSugar CodeFirst 会为其建列并报 NOT NULL 约束失败。
            foreach (var navigation in entityType.GetNavigations())
            {
                mapping.AddKey(mapping._navigations, entityType, tableName, navigation.Name);
            }

            foreach (var skipNavigation in entityType.GetSkipNavigations())
            {
                mapping.AddKey(mapping._navigations, entityType, tableName, skipNavigation.Name);
            }

            // EF 未映射为列的 CLR 属性（[NotMapped] / Ignore() 等）也必须忽略，否则会多建列
            var mappedPropertyNames = entityType.GetProperties()
                .Where(property => property.PropertyInfo is not null)
                .Select(property => property.PropertyInfo!.Name)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var clrProperty in entityType.ClrType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!mappedPropertyNames.Contains(clrProperty.Name))
                {
                    mapping.AddKey(mapping._unmapped, entityType, tableName, clrProperty.Name);
                }
            }

            foreach (var property in entityType.GetProperties())
            {
                if (property.PropertyInfo is null)
                {
                    continue;
                }

                if (IsStoreGeneratedIdentity(entityType, property))
                {
                    mapping.AddKey(mapping._identities, entityType, tableName, property.Name);
                }

                var columnName = ResolveColumnName(property.PropertyInfo, property);
                if (!string.Equals(columnName, property.Name, StringComparison.Ordinal))
                {
                    // SqlSugar 回调只提供实体名与属性，故同时以 CLR 类型名和表名建索引。
                    mapping._columnNames[ColumnKey(entityType.ClrType.Name, property.Name)] = columnName;
                    mapping._columnNames[ColumnKey(tableName, property.Name)] = columnName;
                }

                // 列属性：可空性 / 显式列类型 / 长度
                mapping.AddColumnFacet(mapping._nullables, entityType, tableName, property.Name, property.IsNullable);
                // Doris 要求 AUTO_INCREMENT 列必须是 BIGINT；CLR 的 int/short/byte 自增主键一律映射为 bigint。
                var dorisAutoIncrement = mapping._dbType == global::SqlSugar.DbType.Doris
                    && IsStoreGeneratedIdentity(entityType, property)
                    && SqlSugarDialect.IsNarrowInteger(property.ClrType);
                // 显式列类型优先：已设 DataType 就不再设 Length，否则 SqlSugar 会叠加成 varchar(256)(256)
                if (dorisAutoIncrement)
                {
                    mapping.AddColumnFacet(mapping._columnTypes, entityType, tableName, property.Name, "bigint");
                }
                else if (ResolveColumnType(property.PropertyInfo, property, mapping._dbType) is { } columnType)
                {
                    mapping.AddColumnFacet(mapping._columnTypes, entityType, tableName, property.Name, columnType);
                }
                else if (property.GetMaxLength() is { } maxLength && maxLength > 0)
                {
                    mapping.AddColumnFacet(mapping._lengths, entityType, tableName, property.Name, maxLength);
                }

            }
        }

        return mapping;
    }

    /// <summary>把映射写入 SqlSugar 外部配置回调。</summary>
    public void Apply(ConfigureExternalServices services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.EntityNameService = (type, entity) =>
        {
            if (_tableNames.TryGetValue(type, out var tableName))
            {
                entity.DbTableName = tableName;
            }
        };

        services.EntityService = (property, column) =>
        {
            if (_columnNames.TryGetValue(ColumnKey(column.EntityName, property.Name), out var columnName)
                || _columnNames.TryGetValue(ColumnKey(column.DbTableName, property.Name), out columnName))
            {
                column.DbColumnName = columnName;
            }

            if (Contains(_navigations, column, property.Name) || Contains(_unmapped, column, property.Name))
            {
                column.IsIgnore = true;
                return;
            }

            if (Contains(_primaryKeys, column, property.Name))
            {
                column.IsPrimarykey = true;
            }

            if (Contains(_identities, column, property.Name))
            {
                column.IsIdentity = true;
            }

            if (TryGet(_nullables, column, property.Name, out var isNullable))
            {
                column.IsNullable = isNullable;
            }

            if (TryGet(_lengths, column, property.Name, out var length))
            {
                column.Length = length;
            }

            if (TryGet(_columnTypes, column, property.Name, out var columnType))
            {
                column.DataType = columnType;
            }
        };
    }

    /// <summary>属性是否配置了数据库默认值（HasDefaultValue / HasDefaultValueSql）。以注解为准，不读哨兵值。</summary>
    public static bool HasDatabaseDefault(IReadOnlyProperty property)
        => property.FindAnnotation(RelationalAnnotationNames.DefaultValueSql)?.Value is string sql && sql.Length > 0
           || property.FindAnnotation(RelationalAnnotationNames.DefaultValue)?.Value is not null;

    /// <summary>
    /// 从 EF 模型即时计算某实体的列默认值（物理列名 → SQL 字面量）。
    /// 建表/建脚本处只有 <see cref="IModel" /> 与 CLR 类型，故走此静态入口。
    /// </summary>
    public static IReadOnlyDictionary<string, string> ComputeColumnDefaults(
        IReadOnlyModel model, Type clrType, global::SqlSugar.DbType dbType)
    {
        var entityType = model.FindEntityType(clrType);
        if (entityType is null)
        {
            return EmptyColumnDefaults;
        }

        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in entityType.GetProperties())
        {
            if (ResolveDefaultValue(property, dbType) is { } literal)
            {
                // MySQL 的 TEXT/BLOB 列不支持普通 `DEFAULT 'x'`，须写成表达式 `DEFAULT ('x')`；
                // 对字符串字面量统一加括号（varchar 也接受该写法），HasDefaultValueSql 的原始 SQL 同样处理。
                if (dbType is global::SqlSugar.DbType.MySql or global::SqlSugar.DbType.MySqlConnector
                    or global::SqlSugar.DbType.OceanBase
                    && literal.StartsWith('\'') && literal.EndsWith('\''))
                {
                    literal = $"({literal})";
                }

                defaults[ResolveColumnName(property.PropertyInfo, property)] = literal;
            }
        }

        return defaults;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyColumnDefaults =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private void AddKey(HashSet<string> target, IReadOnlyEntityType entityType, string tableName, string propertyName)
    {
        target.Add(ColumnKey(entityType.ClrType.Name, propertyName));
        target.Add(ColumnKey(tableName, propertyName));
    }

    private void AddColumnFacet<TValue>(
        Dictionary<string, TValue> target,
        IReadOnlyEntityType entityType,
        string tableName,
        string propertyName,
        TValue value)
    {
        target[ColumnKey(entityType.ClrType.Name, propertyName)] = value;
        target[ColumnKey(tableName, propertyName)] = value;
    }

    private bool TryGet<TValue>(Dictionary<string, TValue> source, EntityColumnInfo column, string propertyName, out TValue value)
        => source.TryGetValue(ColumnKey(column.EntityName, propertyName), out value!)
           || source.TryGetValue(ColumnKey(column.DbTableName, propertyName), out value!);

    private bool Contains(HashSet<string> target, EntityColumnInfo column, string propertyName)
        => target.Contains(ColumnKey(column.EntityName, propertyName))
           || target.Contains(ColumnKey(column.DbTableName, propertyName));

    private static string ColumnKey(string? owner, string propertyName) => $"{owner}.{propertyName}";

    /// <summary>
    /// 整型且由数据库在插入时生成（自增标识列）。
    /// 仅限**单列整型主键**：复合主键无法映射为自增列（如 SQLite 的 INTEGER PRIMARY KEY AUTOINCREMENT），
    /// 否则会漏写 EF 已生成的键值，导致 NOT NULL 约束失败。
    /// </summary>
    private static bool IsStoreGeneratedIdentity(IReadOnlyEntityType entityType, IReadOnlyProperty property)
    {
        if (property.ValueGenerated is not (ValueGenerated.OnAdd or ValueGenerated.OnAddOrUpdate))
        {
            return false;
        }

        var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        if (!IdentityTypes.Contains(clrType))
        {
            return false;
        }

        // 值转换后不是整型（如 int→string）的列不能当自增列：SQLite 等要求自增列必须是整型主键
        if (SqlSugarValueConversion.GetProviderClrType(property) is { } providerType
            && !IdentityTypes.Contains(Nullable.GetUnderlyingType(providerType) ?? providerType))
        {
            return false;
        }

        var primaryKey = entityType.FindPrimaryKey();
        return primaryKey is { Properties.Count: 1 } && primaryKey.Properties[0] == property;
    }

    internal static string ResolveTableName(IReadOnlyEntityType entityType)
    {
        if (entityType.FindAnnotation(TableNameAnnotation)?.Value is string configured
            && !string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var attribute = entityType.ClrType.GetCustomAttribute<TableAttribute>();
        return attribute is { Name.Length: > 0 } ? attribute.Name : entityType.ClrType.Name;
    }

    internal static string ResolveColumnName(PropertyInfo? property, IReadOnlyProperty efProperty)
    {
        if (efProperty.FindAnnotation(ColumnNameAnnotation)?.Value is string configured
            && !string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var attribute = property?.GetCustomAttribute<ColumnAttribute>();
        return attribute is { Name.Length: > 0 } ? attribute.Name : efProperty.Name;
    }

    /// <summary>显式列类型：模型注解（HasColumnType）优先，其次 <see cref="ColumnAttribute.TypeName" />，
    /// 再其次由值转换器的 provider 类型推导（如枚举转字符串），最后是 HasPrecision。</summary>
    private static string? ResolveColumnType(PropertyInfo property, IReadOnlyProperty efProperty, global::SqlSugar.DbType dbType)
    {
        if (efProperty.FindAnnotation(ColumnTypeAnnotation)?.Value is string configured
            && !string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        var attribute = property.GetCustomAttribute<ColumnAttribute>();
        if (!string.IsNullOrWhiteSpace(attribute?.TypeName))
        {
            return attribute!.TypeName;
        }

        if (SqlSugarValueConversion.ResolveColumnType(efProperty, dbType) is { } converted)
        {
            return converted;
        }

        var clrType = Nullable.GetUnderlyingType(efProperty.ClrType) ?? efProperty.ClrType;
        if (clrType == typeof(decimal) && FindIntAnnotation(efProperty, PrecisionAnnotations) is int precision)
        {
            var scale = FindIntAnnotation(efProperty, ScaleAnnotations) ?? 2;
            return $"decimal({precision},{scale})";
        }

        // 字符串列：按方言给类型（SQL Server 用 nvarchar，否则中文乱码；其余库保持 varchar/text）。
        if (clrType == typeof(string))
        {
            return SqlSugarDialect.StringColumnType(dbType, efProperty.GetMaxLength());
        }
        return null;
    }

    /// <summary>
    /// 取列默认值的 SQL 字面量。判断“有无默认值”必须读注解：EF 10 的 <c>GetDefaultValue()</c>
    /// 对无默认值的属性也会返回 CLR 哨兵值（如 0），拿它判断会把所有数值列都当成有默认值。
    /// </summary>
    private static string? ResolveDefaultValue(IReadOnlyProperty property, global::SqlSugar.DbType dbType)
    {
        if (property.FindAnnotation(RelationalAnnotationNames.DefaultValueSql)?.Value is string sql && sql.Length > 0)
        {
            return sql;
        }

        if (property.FindAnnotation(RelationalAnnotationNames.DefaultValue)?.Value is not { } modelValue)
        {
            return null;
        }

        // 枚举先经 provider 转换（如按字符串映射 → "Paid"），避免生成 `DEFAULT Paid` 语法错。
        var providerValue = SqlSugarValueConversion.ToProvider(property, modelValue);
        return providerValue is null ? null : ToSqlLiteral(providerValue, dbType);
    }

    private static string ToSqlLiteral(object value, global::SqlSugar.DbType dbType) => value switch
    {
        // MySQL 的 TEXT 列不接受裸 `DEFAULT 'x'`（1067）；表达式形式 `DEFAULT ('x')` 对 varchar/text 均合法。
        string text when dbType is global::SqlSugar.DbType.MySql or global::SqlSugar.DbType.MySqlConnector
            or global::SqlSugar.DbType.OceanBase
            => $"('{text.Replace("'", "''", StringComparison.Ordinal)}')",
        string text => $"'{text.Replace("'", "''", StringComparison.Ordinal)}'",
        char character => $"'{character}'",
        // PostgreSQL 无整型布尔字面量；其余库用 1/0。
        bool flag => dbType == global::SqlSugar.DbType.PostgreSQL
            ? flag ? "true" : "false"
            : flag ? "1" : "0",
        DateTime dateTime => $"'{dateTime:yyyy-MM-dd HH:mm:ss}'",
        DateTimeOffset offset => $"'{offset:yyyy-MM-dd HH:mm:ss}'",
        Guid guid => $"'{guid}'",
        byte[] => throw new NotSupportedException(
            "SqlSugar Provider 暂不支持 byte[] 列的默认值字面量，请改用 HasDefaultValueSql。"),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => throw new NotSupportedException(
            $"SqlSugar Provider 暂不支持该 CLR 类型的默认值字面量：{value.GetType().Name}（请改用 HasDefaultValueSql）。"),
    };

    private static int? FindIntAnnotation(IReadOnlyProperty property, string[] names)
    {
        foreach (var name in names)
        {
            if (property.FindAnnotation(name)?.Value is int value)
            {
                return value;
            }
        }

        return null;
    }
}
