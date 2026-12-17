using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;

namespace SqlSugar.EntityFrameworkCore.Update;

/// <summary>
/// 插入前把 EF 的**当前值**同步到实体对象（CLR 属性）上。
/// </summary>
/// <remarks>
/// 根因（backend 接入时实测）：本 Provider 用 SqlSugar 的实体插入（<c>Insertable(entity)</c>），
/// 它读的是**CLR 属性**；而 EF 的权威值在变更跟踪器的值存储里。两者在“临时值/生成值”场景下会分叉：
/// 例如父实体插入拿到自增主键后，EF 已把子实体外键的当前值更新为新主键，
/// 但子实体的 CLR 属性仍是旧值 0 —— 结果子表外键落库为 0（静默数据错位，实测触发 backend 401）。
/// 这里在插入前做一次同步，使 SqlSugar 读到与 EF 一致的值。
/// </remarks>
internal static class GeneratedKeyPropagator
{
    /// <summary>把 EF 当前值写回实体对象的可写属性（跳过由存储生成的列）。</summary>
    public static void PropagateToEntity(IUpdateEntry entry)
    {
        var entity = entry.ToEntityEntry().Entity;
        if (entity is null)
        {
            return;
        }

        foreach (var property in entry.EntityType.GetProperties())
        {
            if (entry.IsStoreGenerated(property))
            {
                // 自增主键等由数据库生成，插入时不应带值
                continue;
            }

            var propertyInfo = property.PropertyInfo;
            if (propertyInfo is null || !propertyInfo.CanWrite || propertyInfo.GetIndexParameters().Length > 0)
            {
                continue;
            }

            var current = entry.GetCurrentValue(property);
            if (current is null && !propertyInfo.PropertyType.IsValueType)
            {
                if (propertyInfo.GetValue(entity) is not null)
                {
                    propertyInfo.SetValue(entity, null);
                }

                continue;
            }

            if (current is null)
            {
                continue;
            }

            var target = Nullable.GetUnderlyingType(propertyInfo.PropertyType) ?? propertyInfo.PropertyType;
            if (current.GetType() != target && target.IsAssignableFrom(current.GetType()) is false)
            {
                // 类型不匹配时交给 SqlSugar 自行处理，避免强行转换出错
                continue;
            }

            if (!Equals(propertyInfo.GetValue(entity), current))
            {
                propertyInfo.SetValue(entity, current);
            }
        }
    }
}
