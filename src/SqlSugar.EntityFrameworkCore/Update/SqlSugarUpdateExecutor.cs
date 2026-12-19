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
    private readonly global::SqlSugar.DbType _dbType;

    public SqlSugarUpdateExecutor(SqlSugarClient client, global::SqlSugar.DbType dbType)
    {
        _client = client;
        _dbType = dbType;
    }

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

    private static int InsertCore<T>(SqlSugarClient client, global::SqlSugar.DbType dbType, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch)
        where T : class, new()
    {
        GeneratedKeyPropagator.PropagateToEntity(entry);

        var entity = (T)entry.ToEntityEntry().Entity;
        var identityProperty = GetIdentityProperty(entry);
        var useClientGeneratedIdentity = identityProperty is not null
            && SqlSugarDialect.NeedsClientGeneratedIdentity(dbType);
        if (useClientGeneratedIdentity)
        {
            // Insertable 在构造时就读取实体值，必须先把生成主键写入实体。
            SetClientGeneratedIdentity(entry, identityProperty!, entity);
        }

        var emptyGuidKeys = GetEmptyGuidKeyProperties(entry);
        var defaultProperties = GetUnassignedDefaultProperties(entry);
        var ignored = GetNullStringConvertedColumns(entry)
            .Concat(defaultProperties.Select(property => property.Name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var insertable = client.Insertable(entity);
        if (ignored.Length > 0)
        {
            insertable = insertable.IgnoreColumns(ignored);
        }

        int affected;
        if (identityProperty is null)
        {
            affected = insertable.ExecuteCommand();
        }
        else if (useClientGeneratedIdentity)
        {
            insertable = insertable.OffIdentity();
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
        ApplyDatabaseDefaults<T>(client, entry, defaultProperties);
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
        var sqlBuilder = SqlSugarDialect.GetSqlBuilder(client);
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

    /// <summary>该修改列是否必须由单独的 <c>SetColumns</c> 写入 provider 值。</summary>
    private static bool TryGetConvertedSetter(
        SqlSugarClient client,
        IUpdateEntry entry,
        IProperty property,
        out (string Name, object Value) setter)
    {
        setter = default;
        if (!SqlSugarValueConversion.HasConverter(property) || IsEnumHandledBySqlSugar(client, property))
        {
            return false;
        }

        var current = entry.GetCurrentValue(property);
        var providerValue = SqlSugarValueConversion.ToProvider(property, current);
        if (providerValue is null || Equals(providerValue, current))
        {
            // null 保持实体更新路径：SetColumns(name, null) 会把参数定型成 text，PostgreSQL 报 42804。
            // 转换后与原值相同（如已是 UTC 的 DateTime）时实体写入的结果也正确，无需拆成第二条。
            return false;
        }

        setter = (property.Name, providerValue);
        return true;
    }

    /// <summary>供事务判定使用：该条目是否会因值转换发出第二条 UPDATE。</summary>
    internal static bool NeedsConvertedUpdate(SqlSugarClient client, IUpdateEntry entry)
        => GetModifiedProperties(entry).Any(property => TryGetConvertedSetter(client, entry, property, out _));

    /// <summary>供事务判定使用：该新增条目插入后是否还会补写一条转换列 UPDATE。</summary>
    internal static bool NeedsConvertedInsert(SqlSugarClient client, IUpdateEntry entry)
        => entry.EntityType.GetProperties().Any(property =>
            property.PropertyInfo is not null
            && !entry.IsStoreGenerated(property)
            && TryGetConvertedSetter(client, entry, property, out _));

    private static (string[] Columns, List<(string Name, object Value)> Setters) SplitUpdateColumns(
        SqlSugarClient client,
        IUpdateEntry entry,
        IReadOnlyList<IProperty> modified)
    {
        var columns = new List<string>(modified.Count);
        var setters = new List<(string Name, object Value)>();
        foreach (var property in modified)
        {
            if (TryGetConvertedSetter(client, entry, property, out var setter))
            {
                setters.Add(setter);
            }
            else
            {
                columns.Add(property.Name);
            }
        }

        return ([.. columns], setters);
    }

    // 实体对象更新 + 限定列：SqlSugar 按实体属性的 CLR 类型定型参数，null 也能正确写入。
    private static IUpdateable<T> BuildEntityUpdate<T>(SqlSugarClient client, IUpdateEntry entry, IReadOnlyList<string> columns)
        where T : class, new()
        => client.Updateable((T)entry.ToEntityEntry().Entity)
            .UpdateColumns([.. columns])
            .Where(BuildPredicate<T>(entry));

    // 纯表达式更新：绝不携带实体，避免与 SetColumns 混用把未转换的模型值写回。
    private static IUpdateable<T> BuildSetterUpdate<T>(
        SqlSugarClient client,
        IUpdateEntry entry,
        IReadOnlyList<(string Name, object Value)> setters,
        bool useOriginalValues)
        where T : class, new()
    {
        var updateable = client.Updateable<T>().Where(BuildPredicate<T>(entry, useOriginalValues));
        foreach (var (name, value) in setters)
        {
            updateable = updateable.SetColumns(name, value);
        }

        return updateable;
    }

    private static int UpdateCore<T>(SqlSugarClient client, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch)
        where T : class, new()
    {
        var modified = GetModifiedProperties(entry).ToArray();
        if (modified.Length == 0)
        {
            return 0;
        }

        var (columns, setters) = SplitUpdateColumns(client, entry, modified);
        if (setters.Count == 0)
        {
            return CheckAffected(entry, BuildEntityUpdate<T>(client, entry, columns).ExecuteCommand());
        }

        if (columns.Length == 0)
        {
            // 只有转换列：唯一一条 UPDATE 用原值 WHERE，并发令牌不能被削弱。
            return CheckAffected(entry, BuildSetterUpdate<T>(client, entry, setters, useOriginalValues: true).ExecuteCommand());
        }

        // 普通列先写；第一条 0 行立即抛，绝不继续发第二条。
        var affected = CheckAffected(entry, BuildEntityUpdate<T>(client, entry, columns).ExecuteCommand());

        // 并发令牌若被第一条改写，第二条必须用当前值定位，否则会被第一条自己阻断。
        CheckAffected(entry, BuildSetterUpdate<T>(client, entry, setters, useOriginalValues: false).ExecuteCommand());
        return affected;
    }

    private static int DeleteCore<T>(SqlSugarClient client, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch)
        where T : class, new()
        => CheckAffected(entry, client.Deleteable<T>().Where(BuildPredicate<T>(entry)).ExecuteCommand());

    #endregion

    #region 异步写入

    private static async Task<int> InsertCoreAsync<T>(SqlSugarClient client, global::SqlSugar.DbType dbType, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch, CancellationToken cancellationToken)
        where T : class, new()
    {
        GeneratedKeyPropagator.PropagateToEntity(entry);

        var entity = (T)entry.ToEntityEntry().Entity;
        var identityProperty = GetIdentityProperty(entry);
        var useClientGeneratedIdentity = identityProperty is not null
            && SqlSugarDialect.NeedsClientGeneratedIdentity(dbType);
        if (useClientGeneratedIdentity)
        {
            // Insertable 在构造时就读取实体值，必须先把生成主键写入实体。
            SetClientGeneratedIdentity(entry, identityProperty!, entity);
        }

        var emptyGuidKeys = GetEmptyGuidKeyProperties(entry);
        var defaultProperties = GetUnassignedDefaultProperties(entry);
        var ignored = GetNullStringConvertedColumns(entry)
            .Concat(defaultProperties.Select(property => property.Name))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var insertable = client.Insertable(entity);
        if (ignored.Length > 0)
        {
            insertable = insertable.IgnoreColumns(ignored);
        }

        int affected;
        if (identityProperty is null)
        {
            affected = await insertable.ExecuteCommandAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (useClientGeneratedIdentity)
        {
            insertable = insertable.OffIdentity();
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
        await ApplyDatabaseDefaultsAsync<T>(client, entry, defaultProperties, cancellationToken).ConfigureAwait(false);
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

        var (columns, setters) = SplitUpdateColumns(client, entry, modified);
        if (setters.Count == 0)
        {
            return CheckAffected(
                entry,
                await BuildEntityUpdate<T>(client, entry, columns).ExecuteCommandAsync(cancellationToken).ConfigureAwait(false));
        }

        if (columns.Length == 0)
        {
            return CheckAffected(
                entry,
                await BuildSetterUpdate<T>(client, entry, setters, useOriginalValues: true)
                    .ExecuteCommandAsync(cancellationToken)
                    .ConfigureAwait(false));
        }

        var affected = CheckAffected(
            entry,
            await BuildEntityUpdate<T>(client, entry, columns).ExecuteCommandAsync(cancellationToken).ConfigureAwait(false));

        CheckAffected(
            entry,
            await BuildSetterUpdate<T>(client, entry, setters, useOriginalValues: false)
                .ExecuteCommandAsync(cancellationToken)
                .ConfigureAwait(false));
        return affected;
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
    /// <summary>
    /// 插入时因“未赋值”而必须省略的列（数据库默认值列）。判定信号：临时值标记（EF 已生成）、
    /// null（非数值且无临时生成器），或 HasDefaultValue 数值列的值等于 CLR 哨兵值（0/false 等）。
    /// 后果：对有数据库默认值的数值列，显式赋值 0/false 也会按“未赋值”处理、交给数据库默认值——
    /// 这与 EF 自身语义一致（CLR 默认值即“未设置”），不是 bug。
    /// </summary>
    private static IProperty[] GetUnassignedDefaultProperties(IUpdateEntry entry)
        => entry.EntityType.GetProperties()
            .Where(property =>
            {
                if (property.PropertyInfo is null || !SqlSugarModelMapping.HasDatabaseDefault(property))
                {
                    return false;
                }

                // 临时值（ValueGeneratedOnAdd + 转换器）或 null（非数值）是确定信号。
                if (entry.HasTemporaryValue(property) || entry.GetCurrentValue(property) is null)
                {
                    return true;
                }

                // HasDefaultValue(无 ValueGeneratedOnAdd) 的数值列：EF 用 CLR 哨兵值表示“未赋值”，
                // 与 EF 语义一致——显式赋值 CLR 默认值也按未赋值处理（交给数据库默认值）。
                var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                if (!clrType.IsValueType)
                {
                    return false;
                }

                var sentinel = Activator.CreateInstance(clrType);
                return Equals(entry.GetCurrentValue(property), sentinel);
            })
            .ToArray();

    /// <summary>
    /// 插入后回读数据库默认值：按主键（不含并发令牌）在同一 client 会话查询该行，写回 Current/Original
    /// 并清临时标记，避免下次 SaveChanges 误判为修改。查不到行直接抛异常，不静默吞掉。
    /// 仅对“被省略的默认列”调用，避免每条插入都多一条 SELECT。
    /// </summary>
    private static void ApplyDatabaseDefaults<T>(SqlSugarClient client, IUpdateEntry entry, IProperty[] defaultProperties)
        where T : class, new()
    {
        if (defaultProperties.Length == 0)
        {
            return;
        }

        var row = client.Queryable<T>().First(BuildPrimaryKeyPredicate<T>(entry));
        if (row is null)
        {
            throw new InvalidOperationException(
                $"插入后回读默认值失败：按主键未查到 {entry.EntityType.DisplayName()} 的行。");
        }

        foreach (var property in defaultProperties)
        {
            if (property.PropertyInfo?.GetValue(row) is { } value)
            {
                SetDefaultValue(entry, property, value);
            }
        }
    }

    /// <summary>
    /// 回写数据库默认值并同步 Original、清临时标记：
    /// ValueGenerated != Never 走 EF 原生 SetStoreGeneratedValue（同时设 Current/Original 并清 IsTemporary）；
    /// ValueGenerated == Never（如 HasDefaultValueSql 的字符串列）SetStoreGeneratedValue 会抛
    /// “cannot be assigned a value generated by the database”，只能 Current/Original 双写——该类属性
    /// EF 本身不会生成临时值，无临时标记可清。
    /// </summary>
    private static void SetDefaultValue(IUpdateEntry entry, IProperty property, object value)
    {
        if (property.ValueGenerated != ValueGenerated.Never)
        {
            entry.SetStoreGeneratedValue(property, value);
            return;
        }

        var entryProperty = entry.ToEntityEntry().Property(property.Name);
        entryProperty.CurrentValue = value;
        entryProperty.OriginalValue = value;
    }

    private static async Task ApplyDatabaseDefaultsAsync<T>(
        SqlSugarClient client, IUpdateEntry entry, IProperty[] defaultProperties, CancellationToken cancellationToken)
        where T : class, new()
    {
        if (defaultProperties.Length == 0)
        {
            return;
        }

        var row = await client.Queryable<T>().FirstAsync(BuildPrimaryKeyPredicate<T>(entry), cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            throw new InvalidOperationException(
                $"插入后回读默认值失败：按主键未查到 {entry.EntityType.DisplayName()} 的行。");
        }

        foreach (var property in defaultProperties)
        {
            if (property.PropertyInfo?.GetValue(row) is { } value)
            {
                SetDefaultValue(entry, property, value);
            }
        }
    }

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

    /// <summary>把 Doris 客户端生成的主键同时写回 EF 条目和实体对象，供 SqlSugar 显式插入。</summary>
    private static void SetClientGeneratedIdentity(IUpdateEntry entry, IProperty identityProperty, object entity)
    {
        var clrType = Nullable.GetUnderlyingType(identityProperty.ClrType) ?? identityProperty.ClrType;
        var identity = SqlSugarDialect.NextDorisIdentity(clrType);
        entry.SetStoreGeneratedValue(identityProperty, identity);
        identityProperty.PropertyInfo?.SetValue(entity, identity);
    }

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
    /// 插入后回读专用谓词：**只按主键**。不能复用 BuildPredicate（含并发令牌）——
    /// 插入后并发令牌可能尚未回写，带上旧值会查不到行。
    /// </summary>
    private static Expression<Func<T, bool>> BuildPrimaryKeyPredicate<T>(IUpdateEntry entry)
    {
        var parameter = Expression.Parameter(typeof(T), "it");
        Expression? body = null;
        foreach (var property in entry.EntityType.FindPrimaryKey()?.Properties ?? [])
        {
            if (typeof(T).GetProperty(property.Name) is not { } propertyInfo)
            {
                continue;
            }

            var value = entry.GetCurrentValue(property);
            Expression right = value is null
                ? Expression.Constant(null, propertyInfo.PropertyType)
                : propertyInfo.PropertyType == value.GetType()
                    ? Expression.Constant(value, propertyInfo.PropertyType)
                    : Expression.Convert(Expression.Constant(value), propertyInfo.PropertyType);
            var equal = Expression.Equal(Expression.Property(parameter, propertyInfo), right);
            body = body is null ? equal : Expression.AndAlso(body, equal);
        }

        // 不能退化成 `it => true`：影子主键（无 CLR 属性）或无主键时，First() 会取表里任意一行，
        // 把别的行的默认值写回当前实体。显式失败优于静默写错。
        if (body is null)
        {
            throw new NotSupportedException(
                $"SqlSugar Provider 暂不支持“影子主键/无主键”实体在插入后回读数据库默认值："
                + $"{entry.EntityType.DisplayName()} 的主键没有对应的 CLR 属性，无法构造回读谓词。");
        }

        return Expression.Lambda<Func<T, bool>>(body, parameter);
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
            object?[] arguments = method == InsertMethod
                ? [_client, _dbType, entry, batch]
                : [_client, entry, batch];
            return (int)method.MakeGenericMethod(entry.EntityType.ClrType).Invoke(null, arguments)!;
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private async Task<int> ExecuteAsync(MethodInfo method, IUpdateEntry entry, IReadOnlyList<IUpdateEntry> batch, CancellationToken cancellationToken)
    {
        object?[] arguments = method == InsertAsyncMethod
            ? [_client, _dbType, entry, batch, cancellationToken]
            : [_client, entry, batch, cancellationToken];
        var task = (Task<int>)method
            .MakeGenericMethod(entry.EntityType.ClrType)
            .Invoke(null, arguments)!;

        return await task.ConfigureAwait(false);
    }

    #endregion
}
