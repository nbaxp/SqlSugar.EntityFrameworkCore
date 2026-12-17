using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;

using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;

using SqlSugar;

namespace SqlSugar.EntityFrameworkCore.Update;

/// <summary>
/// 把 EF Core 的变更条目（<see cref="IUpdateEntry" />）写入 SqlSugar：
/// Added → Insertable，Modified → Updateable（只写被修改的列），Deleted → Deleteable；
/// 条件由主键 + 并发令牌的“原值”构成，0 行受影响时抛 <see cref="DbUpdateConcurrencyException" />。
/// </summary>
internal sealed class SqlSugarUpdateExecutor
{
    private static readonly MethodInfo InsertMethod = GetCore(nameof(InsertCore));
    private static readonly MethodInfo UpdateMethod = GetCore(nameof(UpdateCore));
    private static readonly MethodInfo DeleteMethod = GetCore(nameof(DeleteCore));
    private static readonly MethodInfo InsertAsyncMethod = GetCore(nameof(InsertCoreAsync));
    private static readonly MethodInfo UpdateAsyncMethod = GetCore(nameof(UpdateCoreAsync));
    private static readonly MethodInfo DeleteAsyncMethod = GetCore(nameof(DeleteCoreAsync));

    private readonly SqlSugarClient _client;

    public SqlSugarUpdateExecutor(SqlSugarClient client) => _client = client;

    /// <summary>按依赖顺序写入全部变更条目（父实体先于子实体，避免外键落成默认值），返回受影响行数。</summary>
    public int SaveChanges(IList<IUpdateEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var affected = 0;
        var batch = UpdateEntryOrderer.Order(entries);
        foreach (var entry in batch)
        {
            affected += entry.EntityState switch
            {
                EntityState.Added => Execute(InsertMethod, entry, batch),
                EntityState.Modified => Execute(UpdateMethod, entry, batch),
                EntityState.Deleted => Execute(DeleteMethod, entry, batch),
                _ => 0
            };
        }

        return affected;
    }

    /// <summary>异步按依赖顺序写入全部变更条目，返回受影响行数。</summary>
    public async Task<int> SaveChangesAsync(IList<IUpdateEntry> entries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var affected = 0;
        var batch = UpdateEntryOrderer.Order(entries);
        foreach (var entry in batch)
        {
            affected += entry.EntityState switch
            {
                EntityState.Added => await ExecuteAsync(InsertAsyncMethod, entry, batch, cancellationToken).ConfigureAwait(false),
                EntityState.Modified => await ExecuteAsync(UpdateAsyncMethod, entry, batch, cancellationToken).ConfigureAwait(false),
                EntityState.Deleted => await ExecuteAsync(DeleteAsyncMethod, entry, batch, cancellationToken).ConfigureAwait(false),
                _ => 0
            };
        }

        return affected;
    }

    #region 同步写入

    private static int InsertCore<T>(SqlSugarClient client, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch)
        where T : class, new()
    {
        GeneratedKeyPropagator.PropagateToEntity(entry);

        var entity = (T)entry.ToEntityEntry().Entity;
        var identityProperty = GetIdentityProperty(entry);
        var emptyGuidKeys = GetEmptyGuidKeyProperties(entry);
        var defaultedProperties = GetDatabaseDefaultProperties(entry);
        var insertable = client.Insertable(entity);
        var ignoredColumns = GetNullStringConvertedColumns(entry).ToList();
        ignoredColumns.AddRange(defaultedProperties.Select(property => property.Name));
        if (ignoredColumns.Count > 0)
        {
            insertable = insertable.IgnoreColumns([.. ignoredColumns]);
        }

        int affected;
        if (identityProperty is null)
        {
            affected = insertable.ExecuteCommand();
        }
        else
        {
            var identity = identityProperty.ClrType == typeof(long)
                ? insertable.ExecuteReturnBigIdentity()
                : (long)insertable.ExecuteReturnIdentity();

            entry.SetStoreGeneratedValue(identityProperty, Convert.ChangeType(identity, identityProperty.ClrType));
            affected = 1;
        }

        CorrectEmptyGuidPrimaryKeys(client, entry, entity, emptyGuidKeys);
        ApplyDatabaseDefaults<T>(client, entry, defaultedProperties);
        ApplyConvertedValues<T>(client, entry);
        return affected;
    }

    /// <summary>
    /// 找出“值为空 Guid 的主键属性”。SqlSugar 的 <c>Insertable</c> 会把空 Guid 主键自动改写成 <c>Guid.NewGuid()</c>
    /// （<c>InsertableHelper._ExecuteCommand</c>），而 EF（含 EFCore.Sqlite）的语义是按原值写入，
    /// 因此需要把这些主键修正回空 Guid（backend 的 host 租户就是以 <c>Guid.Empty</c> 为主键）。
    /// </summary>
    private static List<IProperty> GetEmptyGuidKeyProperties(IUpdateEntry entry)
    {
        var keys = entry.EntityType.FindPrimaryKey()?.Properties;
        if (keys is null)
        {
            return [];
        }

        var result = new List<IProperty>();
        foreach (var property in keys)
        {
            if (property.PropertyInfo is null)
            {
                continue;
            }

            var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
            if (clrType != typeof(Guid))
            {
                continue;
            }

            if (entry.GetCurrentValue(property) is Guid value && value == Guid.Empty)
            {
                result.Add(property);
            }
        }

        return result;
    }

    /// <summary>把被 SqlSugar 改写的空 Guid 主键改回 <see cref="Guid.Empty" />（实体对象与数据库行都改）。</summary>
    private static void CorrectEmptyGuidPrimaryKeys(SqlSugarClient client, IUpdateEntry entry, object entity, List<IProperty> emptyGuidKeys)
    {
        foreach (var (sql, parameters) in BuildEmptyGuidKeyCorrections(client, entry, entity, emptyGuidKeys))
        {
            client.Ado.ExecuteCommand(sql, parameters);
        }
    }

    private static async Task CorrectEmptyGuidPrimaryKeysAsync(SqlSugarClient client, IUpdateEntry entry, object entity, List<IProperty> emptyGuidKeys, CancellationToken cancellationToken)
    {
        foreach (var (sql, parameters) in BuildEmptyGuidKeyCorrections(client, entry, entity, emptyGuidKeys))
        {
            await client.Ado.ExecuteCommandAsync(sql, parameters).ConfigureAwait(false);
        }
    }

    /// <summary>构造修正语句并同步实体对象上的值。</summary>
    private static List<(string Sql, SugarParameter[] Parameters)> BuildEmptyGuidKeyCorrections(
        SqlSugarClient client,
        IUpdateEntry entry,
        object entity,
        List<IProperty> emptyGuidKeys)
    {
        var corrections = new List<(string Sql, SugarParameter[] Parameters)>();
        if (emptyGuidKeys.Count == 0)
        {
            return corrections;
        }

        var keyword = client.Ado.SqlParameterKeyWord;
        // 用 SqlSugar 自己的标识符翻译（与建表一致；否则 PG 下大小写不匹配会报 relation 不存在）
        var sqlBuilder = ((DbMaintenanceProvider)client.DbMaintenance).SqlBuilder;
        var table = sqlBuilder.GetTranslationTableName(SqlSugarModelMapping.ResolveTableName(entry.EntityType));

        foreach (var property in emptyGuidKeys)
        {
            var propertyInfo = property.PropertyInfo!;
            var fabricated = propertyInfo.GetValue(entity) as Guid?;

            // 不论是否被改写，实体对象上都还原为 Guid.Empty（EF 侧的当前值就是它）
            propertyInfo.SetValue(entity, Guid.Empty);
            if (fabricated is null || fabricated == Guid.Empty)
            {
                continue;
            }

            var column = sqlBuilder.GetTranslationColumnName(SqlSugarModelMapping.ResolveColumnName(propertyInfo, property));
            corrections.Add((
                $"UPDATE {table} SET {column} = {keyword}p0 WHERE {column} = {keyword}p1",
                [new SugarParameter($"{keyword}p0", Guid.Empty), new SugarParameter($"{keyword}p1", fabricated)]));
        }

        return corrections;
    }

    /// <summary>
    /// 插入后把“有值转换器”的属性改写成转换后的 provider 值（仅在**确需**时）。
    /// 枚举已由 SqlSugar 自己按字符串写入（<c>MoreSettings.TableEnumIsString</c>），故此处不再处理；
    /// 剩下的是 SqlSugar 不认的转换（如 DateTime→UTC）：主写入写的是原值，这里补一条 <c>Updateable</c> 写转换值。
    /// 若转换后与原值相同（如已是 UTC 的 DateTime）或为 null，则不补——避免多余的二次操作。
    /// </summary>
    private static int ApplyConvertedValues<T>(SqlSugarClient client, IUpdateEntry entry)
        where T : class, new()
    {
        var converted = entry.EntityType.GetProperties()
            .Where(property => property.PropertyInfo is not null
                               && !entry.IsStoreGenerated(property)
                               && SqlSugarValueConversion.HasConverter(property)
                               && !IsEnumHandledBySqlSugar(client, property))
            .ToList();
        if (converted.Count == 0)
        {
            return 0;
        }

        var updateable = client.Updateable<T>().Where(BuildPredicate<T>(entry, useOriginalValues: false));
        var hasSetter = false;
        foreach (var property in converted)
        {
            var current = entry.GetCurrentValue(property);
            var providerValue = SqlSugarValueConversion.ToProvider(property, current);
            if (providerValue is null)
            {
                // null 无需转换：主写入（insert/update）已按原值写入。
                // 且 SqlSugar 对 null 值会把参数定成 String，PostgreSQL 上会与 timestamp 列冲突：
                // 42804 column "birthday" is of type timestamp but expression is of type text。
                continue;
            }

            if (Equals(providerValue, current))
            {
                // 转换后与原值相同（如已是 UTC 的 DateTime）：主写入写的就是正确值，无需补写。
                continue;
            }

            updateable = updateable.SetColumns(property.Name, providerValue);
            hasSetter = true;
        }

        if (!hasSetter)
        {
            return 0;
        }

        return updateable.ExecuteCommand();
    }

    /// <summary>
    /// 枚举属性是否已由 SqlSugar 直接按字符串写入（<c>MoreSettings.TableEnumIsString</c>，仅当模型里所有枚举都映射为字符串时开启）。
    /// 是则无需再“插入后补一条 UPDATE”——那正是二次操作的来源。
    /// </summary>
    private static bool IsEnumHandledBySqlSugar(SqlSugarClient client, IProperty property)
        => client.CurrentConnectionConfig.MoreSettings?.TableEnumIsString == true
           && (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType).IsEnum;

    private static int UpdateCore<T>(SqlSugarClient client, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch)
        where T : class, new()
    {
        var modified = GetModifiedProperties(entry).ToArray();
        if (modified.Length == 0)
        {
            return 0;
        }

        var (columns, setters) = SplitConvertedColumns(client, entry, modified);
        return CheckAffected(entry, BuildUpdate<T>(client, entry, columns, setters).ExecuteCommand());
    }

    /// <summary>
    /// 拆分更新列：**非枚举值转换列**（枚举由 <c>TableEnumIsString</c> 交给 SqlSugar，保持原路径）不能走实体更新——
    /// SqlSugar 会按实体属性的 CLR 类型把模型值原样写入，转换器根本没参与，落库的是未转换值。
    /// 这类列改由 <c>SetColumns</c> 写入 provider 值；转换后为 null 的列仍走实体更新
    /// （<c>SetColumns(name, null)</c> 会把参数定型成 text，PostgreSQL 报 42804）。
    /// </summary>
    private static (string[] Columns, List<(string Name, object Value)> Setters) SplitConvertedColumns(
        SqlSugarClient client,
        IUpdateEntry entry,
        IReadOnlyList<IProperty> modified)
    {
        var columns = new List<string>(modified.Count);
        var setters = new List<(string Name, object Value)>();
        foreach (var property in modified)
        {
            if (!SqlSugarValueConversion.HasConverter(property) || IsEnumHandledBySqlSugar(client, property))
            {
                columns.Add(property.Name);
                continue;
            }

            var providerValue = SqlSugarValueConversion.ToProvider(property, entry.GetCurrentValue(property));
            if (providerValue is null)
            {
                columns.Add(property.Name);
                continue;
            }

            setters.Add((property.Name, providerValue));
        }

        return ([.. columns], setters);
    }

    /// <summary>
    /// 构建 UPDATE：有普通列时用“实体对象 + 限定列”（SqlSugar 按属性的 CLR 类型定型参数，null 能正确写入）；
    /// 只剩转换列时直接用 <c>Updateable&lt;T&gt;()</c> + <c>SetColumns</c>（不能带实体，否则会写回全部列的模型值）。
    /// </summary>
    private static IUpdateable<T> BuildUpdate<T>(
        SqlSugarClient client,
        IUpdateEntry entry,
        IReadOnlyList<string> columns,
        IReadOnlyList<(string Name, object Value)> setters)
        where T : class, new()
    {
        var updateable = columns.Count == 0
            ? client.Updateable<T>()
            : client.Updateable((T)entry.ToEntityEntry().Entity).UpdateColumns([.. columns]);

        updateable = updateable.Where(BuildPredicate<T>(entry));
        foreach (var (name, value) in setters)
        {
            updateable = updateable.SetColumns(name, value);
        }

        return updateable;
    }

    private static int DeleteCore<T>(SqlSugarClient client, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch)
        where T : class, new()
        => CheckAffected(entry, client.Deleteable<T>().Where(BuildPredicate<T>(entry)).ExecuteCommand());

    #endregion

    #region 异步写入

    private static async Task<int> InsertCoreAsync<T>(SqlSugarClient client, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch, CancellationToken cancellationToken)
        where T : class, new()
    {
        GeneratedKeyPropagator.PropagateToEntity(entry);

        var entity = (T)entry.ToEntityEntry().Entity;
        var identityProperty = GetIdentityProperty(entry);
        var emptyGuidKeys = GetEmptyGuidKeyProperties(entry);
        var defaultedProperties = GetDatabaseDefaultProperties(entry);
        var insertable = client.Insertable(entity);
        var ignoredColumns = GetNullStringConvertedColumns(entry).ToList();
        ignoredColumns.AddRange(defaultedProperties.Select(property => property.Name));
        if (ignoredColumns.Count > 0)
        {
            insertable = insertable.IgnoreColumns([.. ignoredColumns]);
        }

        int affected;
        if (identityProperty is null)
        {
            affected = await insertable.ExecuteCommandAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var identity = identityProperty.ClrType == typeof(long)
                ? await insertable.ExecuteReturnBigIdentityAsync(cancellationToken).ConfigureAwait(false)
                : (long)await insertable.ExecuteReturnIdentityAsync(cancellationToken).ConfigureAwait(false);

            entry.SetStoreGeneratedValue(identityProperty, Convert.ChangeType(identity, identityProperty.ClrType));
            affected = 1;
        }

        await CorrectEmptyGuidPrimaryKeysAsync(client, entry, entity, emptyGuidKeys, cancellationToken).ConfigureAwait(false);
        await ApplyDatabaseDefaultsAsync<T>(client, entry, defaultedProperties, cancellationToken).ConfigureAwait(false);
        await ApplyConvertedValuesAsync<T>(client, entry, cancellationToken).ConfigureAwait(false);
        return affected;
    }

    private static async Task<int> ApplyConvertedValuesAsync<T>(SqlSugarClient client, IUpdateEntry entry, CancellationToken cancellationToken)
        where T : class, new()
    {
        var converted = entry.EntityType.GetProperties()
            .Where(property => property.PropertyInfo is not null
                               && !entry.IsStoreGenerated(property)
                               && SqlSugarValueConversion.HasConverter(property)
                               && !IsEnumHandledBySqlSugar(client, property))
            .ToList();
        if (converted.Count == 0)
        {
            return 0;
        }

        var updateable = client.Updateable<T>().Where(BuildPredicate<T>(entry, useOriginalValues: false));
        var hasSetter = false;
        foreach (var property in converted)
        {
            var current = entry.GetCurrentValue(property);
            var providerValue = SqlSugarValueConversion.ToProvider(property, current);
            if (providerValue is null)
            {
                // null 无需转换：主写入（insert/update）已按原值写入。
                // 且 SqlSugar 对 null 值会把参数定成 String，PostgreSQL 上会与 timestamp 列冲突：
                // 42804 column "birthday" is of type timestamp but expression is of type text。
                continue;
            }

            if (Equals(providerValue, current))
            {
                // 转换后与原值相同（如已是 UTC 的 DateTime）：主写入写的就是正确值，无需补写。
                continue;
            }

            updateable = updateable.SetColumns(property.Name, providerValue);
            hasSetter = true;
        }

        if (!hasSetter)
        {
            return 0;
        }

        return await updateable.ExecuteCommandAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> UpdateCoreAsync<T>(SqlSugarClient client, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch, CancellationToken cancellationToken)
        where T : class, new()
    {
        var modified = GetModifiedProperties(entry).ToArray();
        if (modified.Length == 0)
        {
            return 0;
        }

        var (columns, setters) = SplitConvertedColumns(client, entry, modified);
        return CheckAffected(
            entry,
            await BuildUpdate<T>(client, entry, columns, setters).ExecuteCommandAsync(cancellationToken).ConfigureAwait(false));
    }

    private static async Task<int> DeleteCoreAsync<T>(SqlSugarClient client, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch, CancellationToken cancellationToken)
        where T : class, new()
        => CheckAffected(
            entry,
            await client.Deleteable<T>().Where(BuildPredicate<T>(entry)).ExecuteCommandAsync(cancellationToken).ConfigureAwait(false));

    #endregion

    #region 元数据

    /// <summary>
    /// 找出“值为 null 且转字符串”的可空转换列，插入时**排除**这些列（列可空 → 省略即 NULL）。
    /// </summary>
    /// <remarks>
    /// 原因：SqlSugar 对 **null 的可空枚举** 会把参数定型成 <c>Int64</c>（非 null 的枚举被 <c>TableEnumIsString</c> 转成字符串），
    /// 而列是 string（建表为 text/varchar）→ SQL Server 报
    /// <c>Operand type clash: bigint is incompatible with text</c>（SQLite/MySQL 宽松，故此前未暴露）。
    /// 列为可空、值为 null 时省略该列，结果仍是 NULL，语义不变。
    /// </remarks>
    private static string[] GetNullStringConvertedColumns(IUpdateEntry entry)
    {
        List<string>? names = null;
        foreach (var property in entry.EntityType.GetProperties())
        {
            if (property.PropertyInfo is null
                || !property.IsNullable
                || SqlSugarValueConversion.GetProviderClrType(property) != typeof(string)
                || entry.GetCurrentValue(property) is not null)
            {
                continue;
            }

            (names ??= []).Add(property.Name);
        }

        return names is null ? [] : [.. names];
    }

    /// <summary>WHERE 条件：主键 + 并发令牌，均取“原值”（对齐 EF 语义）。</summary>
    private static IReadOnlyList<IProperty> GetWhereProperties(IUpdateEntry entry)
    {
        var properties = new List<IProperty>();
        var primaryKey = entry.EntityType.FindPrimaryKey();
        if (primaryKey is not null)
        {
            properties.AddRange(primaryKey.Properties);
        }

        foreach (var property in entry.EntityType.GetProperties())
        {
            if (property.IsConcurrencyToken
                && property.ValueGenerated == ValueGenerated.Never
                && !properties.Contains(property))
            {
                properties.Add(property);
            }
        }

        return properties;
    }

    private static IEnumerable<IProperty> GetModifiedProperties(IUpdateEntry entry)
        => entry.EntityType
            .GetProperties()
            .Where(property => property.PropertyInfo is not null
                               && !property.IsPrimaryKey()
                               && entry.IsModified(property));

    /// <summary>单列整型自增主键（StoreGenerated 场景）才回读标识值。</summary>
    private static IProperty? GetIdentityProperty(IUpdateEntry entry)
    {
        var primaryKey = entry.EntityType.FindPrimaryKey();
        if (primaryKey is null || primaryKey.Properties.Count != 1)
        {
            return null;
        }

        var property = primaryKey.Properties[0];
        if (property.ValueGenerated is not (ValueGenerated.OnAdd or ValueGenerated.OnAddOrUpdate))
        {
            return null;
        }

        var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        return clrType == typeof(int) || clrType == typeof(long) || clrType == typeof(short) || clrType == typeof(byte)
            ? property
            : null;
    }

    /// <summary>
    /// 本次插入中“值应由数据库默认值产生”的属性：列声明了 <c>HasDefaultValue</c>/<c>HasDefaultValueSql</c>，
    /// 且当前值仍是 Sentinel（EF 语义：等于哨兵值即“调用方没赋值”）。
    /// 这些列必须从 INSERT 里省略，否则写进去的是 <c>default</c>，数据库默认值永远不生效。
    /// </summary>
    private static List<IProperty> GetDatabaseDefaultProperties(IUpdateEntry entry)
    {
        var entityEntry = entry.ToEntityEntry();
        var result = new List<IProperty>();
        foreach (var property in entry.EntityType.GetProperties())
        {
            if (property.PropertyInfo is null
                || property.IsPrimaryKey()
                || property.FindAnnotation(RelationalAnnotationNames.DefaultValueSql) is null
                   && property.FindAnnotation(RelationalAnnotationNames.DefaultValue) is null)
            {
                continue;
            }

            // 两种“未赋值”都要省略：值仍是 Sentinel（EF 语义），或 EF 已把它标成临时值（生成列）。
            var current = entry.GetCurrentValue(property);
            if (current is null
                || Equals(current, property.Sentinel)
                || entityEntry.Property(property.Name).IsTemporary)
            {
                result.Add(property);
            }
        }

        return result;
    }

    /// <summary>
    /// 插入后回读“数据库默认值”列：不回读会让实体上残留 CLR 默认值（与 EF 契约不符）。
    /// 注意：不能用 <see cref="IUpdateEntry.SetStoreGeneratedValue" />——<c>HasDefaultValue</c> 在 EF 10 里
    /// 不会把属性标成 <c>ValueGenerated.OnAdd</c>，EF 会拒绝“给非存储生成属性赋存储生成值”。
    /// </summary>
    private static void ApplyDatabaseDefaults<T>(SqlSugarClient client, IUpdateEntry entry, IReadOnlyList<IProperty> properties)
        where T : class, new()
    {
        if (properties.Count == 0)
        {
            return;
        }

        var stored = client.Queryable<T>().Where(BuildPredicate<T>(entry, useOriginalValues: false)).First();
        if (stored is null)
        {
            return;
        }

        ApplyDatabaseDefaultsToEntry(entry, stored, properties);
    }

    /// <summary>
    /// 把数据库生成的真实值写回条目：存储生成属性走 <see cref="IUpdateEntry.SetStoreGeneratedValue" />（同时清掉临时值标记），
    /// 其余（<c>HasDefaultValue</c> 不改变 <c>ValueGenerated</c>）只能走 <c>CurrentValue</c>。
    /// </summary>
    private static void ApplyDatabaseDefaultsToEntry<T>(IUpdateEntry entry, T stored, IReadOnlyList<IProperty> properties)
        where T : class
    {
        var entityEntry = entry.ToEntityEntry();
        foreach (var property in properties)
        {
            var value = property.PropertyInfo!.GetValue(stored);
            if (property.ValueGenerated == ValueGenerated.Never)
            {
                entityEntry.Property(property.Name).CurrentValue = value;
                continue;
            }

            entry.SetStoreGeneratedValue(property, value);
        }
    }

    private static async Task ApplyDatabaseDefaultsAsync<T>(
        SqlSugarClient client,
        IUpdateEntry entry,
        IReadOnlyList<IProperty> properties,
        CancellationToken cancellationToken)
        where T : class, new()
    {
        if (properties.Count == 0)
        {
            return;
        }

        var stored = await client.Queryable<T>()
            .Where(BuildPredicate<T>(entry, useOriginalValues: false))
            .FirstAsync(cancellationToken)
            .ConfigureAwait(false);
        if (stored is null)
        {
            return;
        }

        ApplyDatabaseDefaultsToEntry(entry, stored, properties);
    }

    private static Expression<Func<T, bool>> BuildPredicate<T>(IUpdateEntry entry, bool useOriginalValues = true)
    {
        var parameter = Expression.Parameter(typeof(T), "it");
        Expression? body = null;

        foreach (var property in GetWhereProperties(entry))
        {
            var propertyInfo = typeof(T).GetProperty(property.Name);
            if (propertyInfo is null)
            {
                continue;
            }

            var left = Expression.Property(parameter, propertyInfo);
            var value = useOriginalValues
                ? entry.GetOriginalValue(property) ?? entry.GetCurrentValue(property)
                : entry.GetCurrentValue(property);
            Expression right = value is null
                ? Expression.Constant(null, propertyInfo.PropertyType)
                : propertyInfo.PropertyType == value.GetType()
                    ? Expression.Constant(value, propertyInfo.PropertyType)
                    : Expression.Convert(Expression.Constant(value), propertyInfo.PropertyType);

            var equal = Expression.Equal(left, right);
            body = body is null ? equal : Expression.AndAlso(body, equal);
        }

        body ??= Expression.Constant(true);
        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }

    /// <summary>受影响 0 行代表并发冲突（行已被并发修改或删除）。</summary>
    private static int CheckAffected(IUpdateEntry entry, int affected)
        => affected == 0
            ? throw new DbUpdateConcurrencyException(
                $"预期影响 1 行，实际 0 行。实体类型：{entry.EntityType.DisplayName()}。",
                [entry])
            : affected;

    #endregion

    #region 反射派发

    private static MethodInfo GetCore(string name)
        => typeof(SqlSugarUpdateExecutor).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;

    private int Execute(MethodInfo method, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch)
    {
        try
        {
            return (int)method.MakeGenericMethod(entry.EntityType.ClrType).Invoke(null, [_client, entry, batch])!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private async Task<int> ExecuteAsync(MethodInfo method, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch, CancellationToken cancellationToken)
    {
        var task = (Task<int>)method
            .MakeGenericMethod(entry.EntityType.ClrType)
            .Invoke(null, [_client, entry, batch, cancellationToken])!;

        return await task.ConfigureAwait(false);
    }

    #endregion
}
