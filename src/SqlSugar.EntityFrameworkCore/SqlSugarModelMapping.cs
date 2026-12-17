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
    private readonly Dictionary<Type, Dictionary<string, string>> _columnDefaults = [];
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
                // 显式列类型优先：已设 DataType 就不再设 Length，否则 SqlSugar 会叠加成 varchar(256)(256)
                if (ResolveColumnType(property.PropertyInfo, property, mapping._dbType) is { } columnType)
                {
                    mapping.AddColumnFacet(mapping._columnTypes, entityType, tableName, property.Name, columnType);
                }
                else if (property.GetMaxLength() is { } maxLength && maxLength > 0)
                {
                    mapping.AddColumnFacet(mapping._lengths, entityType, tableName, property.Name, maxLength);
                }

                // 列默认值（HasDefaultValue / HasDefaultValueSql）：SqlSugar 的 DDL 模板**不渲染** DefaultValue
                // （实测 SQLite 整段丢失），故由 Provider 在建表 / 建脚本时自行注入。
                if (ResolveDefaultValue(property, mapping._dbType) is { } defaultValue)
                {
                    if (!mapping._columnDefaults.TryGetValue(entityType.ClrType, out var defaults))
                    {
                        defaults = new Dictionary<string, string>(StringComparer.Ordinal);
                        mapping._columnDefaults[entityType.ClrType] = defaults;
                    }

                    defaults[property.Name] = defaultValue;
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

    /// <summary>取该实体的列默认值（属性名 → 已格式化的 SQL 字面量）；无默认值时返回空。</summary>
    public IReadOnlyDictionary<string, string> GetColumnDefaults(Type clrType)
        => _columnDefaults.TryGetValue(clrType, out var defaults) ? defaults : EmptyColumnDefaults;

    private static readonly Dictionary<string, string> EmptyColumnDefaults = [];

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
    /// 列的数据库默认值：<c>HasDefaultValueSql</c> 原样使用（它本身就是 SQL 片段），
    /// <c>HasDefaultValue</c> 按 CLR 值格式化为 SQL 字面量。
    /// </summary>
    private static string? ResolveDefaultValue(IReadOnlyProperty property, global::SqlSugar.DbType dbType)
    {
        // 必须读注解：EF 10 的 `GetDefaultValue()` 在没有注解时也会返回属性的 Sentinel（如 0），不能用来判断“有没有默认值”。
        if (property.FindAnnotation(RelationalAnnotationNames.DefaultValueSql)?.Value is string defaultSql
            && defaultSql.Length > 0)
        {
            return defaultSql;
        }

        return property.FindAnnotation(RelationalAnnotationNames.DefaultValue)?.Value is { } value
            ? ToSqlLiteral(value, dbType)
            : null;
    }

    private static string ToSqlLiteral(object value, global::SqlSugar.DbType dbType) => value switch
    {
        string text => $"'{text.Replace("'", "''")}'",
        char character => $"'{character}'",
        // PostgreSQL 没有整型布尔字面量（`DEFAULT 1` 会报 42804 类型不符）；其余库用 1/0。
        bool flag => dbType is global::SqlSugar.DbType.PostgreSQL
            ? flag ? "true" : "false"
            : flag ? "1" : "0",
        DateTime dateTime => $"'{dateTime:yyyy-MM-dd HH:mm:ss}'",
        DateTimeOffset offset => $"'{offset:yyyy-MM-dd HH:mm:ss}'",
        Guid guid => $"'{guid}'",
        Enum enumeration => Convert.ToInt64(enumeration, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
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
