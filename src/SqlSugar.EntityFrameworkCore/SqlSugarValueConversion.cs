using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// EF 值转换（<c>HasConversion</c>）在读写两侧的落地：
/// 写入前把模型值转成 provider 值，读回后把 provider 值转回模型值，并让建表使用 provider 列类型。
/// 主项目用全局配置给**所有枚举**加了 <c>HasConversion&lt;string&gt;()</c>、给所有 <c>DateTime</c> 加了 UTC 转换，
/// 因此这一层是存储格式兼容的必需项（枚举必须以字符串存、DateTime 必须按 UTC 存）。
/// </summary>
/// <remarks>
/// **枚举特例**：当模型里所有（非 owned）枚举都映射为字符串时，Provider 会给 SqlSugar 开
/// <c>MoreSettings.TableEnumIsString</c>（见 <see cref="SqlSugarClientProvider" />），使枚举的**写入与读取**由 SqlSugar 自己按字符串处理，
/// 从而插入无需事后补写（见 <c>SqlSugarUpdateExecutor</c>）。
/// 但**查询谓词里的枚举常量**仍是按值类型绑定整型（实测 PG 报 <c>42883</c>），故仍需
/// <c>SqlSugarValueConversionRewriter</c> 改写。
/// </remarks>
internal static class SqlSugarValueConversion
{
    /// <summary>按模型缓存的“所有枚举都映射为字符串”判定（模型是单例，缓存安全）。</summary>
    private static readonly ConditionalWeakTable<IModel, StrongBox<bool>> EnumStringFlags = new();

    /// <summary>按模型缓存的“读取回转换计划”：每个 CLR 类型只算一次需要回转换的属性，避免逐行反射与转换器查找。</summary>
    private static readonly ConditionalWeakTable<IModel, ReadConversionPlan> ReadPlans = new();

    /// <summary>
    /// 取属性的值转换器：EF 两种存放位置都要看——
    /// 显式 <c>HasConversion(lambda)</c> 存在属性注解上（`GetValueConverter`），
    /// 而枚举等“兼容转换”会被归并进类型映射（`GetTypeMapping().Converter`）。
    /// </summary>
    private static ValueConverter? GetConverter(IReadOnlyProperty property)
        => property.GetValueConverter() ?? property.GetTypeMapping().Converter;

    /// <summary>取属性值转换器的 provider 类型（无转换器时为 null）。</summary>
    public static Type? GetProviderClrType(IReadOnlyProperty property) => GetConverter(property)?.ProviderClrType;

    /// <summary>该属性是否配置了值转换器。</summary>
    public static bool HasConverter(IReadOnlyProperty? property) => property is not null && GetConverter(property) is not null;

    /// <summary>模型里**所有**（非 owned）枚举属性是否都映射为字符串（决定是否开 <c>TableEnumIsString</c>，以及枚举是否交给 SqlSugar 处理）。</summary>
    public static bool AllEnumsMapToString(IModel model)
        => EnumStringFlags.GetValue(model, static key => new StrongBox<bool>(ComputeAllEnumsMapToString(key))).Value;

    /// <summary>模型值 → provider 值（写入用）。无转换器时原样返回。</summary>
    public static object? ToProvider(IReadOnlyProperty property, object? value)
    {
        var converter = GetConverter(property);
        return converter is null || value is null ? value : converter.ConvertToProvider(value);
    }

    /// <summary>由转换器 provider 类型推导建表列类型（目前只处理 string，即枚举转字符串的场景）。</summary>
    public static string? ResolveColumnType(IReadOnlyProperty property, global::SqlSugar.DbType dbType)
    {
        var converter = GetConverter(property);
        if (converter is null || converter.ProviderClrType != typeof(string))
        {
            return null;
        }

        return SqlSugarDialect.StringColumnType(dbType, property.GetMaxLength());
    }

    /// <summary>
    /// provider 值 → 模型值（读回后调用）。
    /// 仅当属性当前值确实是 provider 类型时才转换——SqlSugar 已能自行把字符串列读成枚举，
    /// 此时值已是模型类型，再转一次会抛异常。
    /// </summary>
    public static void ApplyReadConversion(DbContext context, IEnumerable entities)
    {
        var plan = ReadPlans.GetValue(context.Model, static model => BuildReadPlan(model));
        if (plan.ByType.Count == 0)
        {
            return;
        }

        foreach (var entity in entities)
        {
            if (entity is null || !plan.ByType.TryGetValue(entity.GetType(), out var converters))
            {
                continue;
            }

            foreach (var (propertyInfo, converter) in converters)
            {
                var value = propertyInfo.GetValue(entity);
                var providerType = Nullable.GetUnderlyingType(converter.ProviderClrType) ?? converter.ProviderClrType;
                if (value is null || !providerType.IsInstanceOfType(value))
                {
                    continue;
                }

                propertyInfo.SetValue(entity, converter.ConvertFromProvider(value));
            }
        }
    }

    private static bool ComputeAllEnumsMapToString(IModel model)
    {
        foreach (var entityType in model.GetEntityTypes())
        {
            if (entityType.IsOwned())
            {
                continue;
            }

            foreach (var property in entityType.GetProperties())
            {
                var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                if (clrType.IsEnum && GetProviderClrType(property) != typeof(string))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static ReadConversionPlan BuildReadPlan(IModel model)
    {
        var byType = new Dictionary<Type, (PropertyInfo Property, ValueConverter Converter)[]>();

        foreach (var entityType in model.GetEntityTypes())
        {
            var converters = new List<(PropertyInfo, ValueConverter)>();
            foreach (var property in entityType.GetProperties())
            {
                // 保留全部带转换器的属性；是否真需要回转换由运行时的“值是否已是 provider 类型”守卫决定。
                if (GetConverter(property) is { } converter && property.PropertyInfo is { } propertyInfo)
                {
                    converters.Add((propertyInfo, converter));
                }
            }

            if (converters.Count > 0)
            {
                byType[entityType.ClrType] = converters.ToArray();
            }
        }

        return new ReadConversionPlan(byType);
    }

    private sealed record ReadConversionPlan(Dictionary<Type, (PropertyInfo Property, ValueConverter Converter)[]> ByType);
}
