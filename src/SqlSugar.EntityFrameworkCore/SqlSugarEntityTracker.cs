using Microsoft.EntityFrameworkCore.ChangeTracking.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 把 SqlSugar 物化出来的实体注册到 EF Core 的变更跟踪器：
/// 命中已跟踪的相同主键时做标识解析（复用已跟踪实例），否则以 Unchanged 状态附加。
/// 这样「查询 → 改属性 → SaveChanges」才能被 EF Core 侦测到。
/// </summary>
internal static class SqlSugarEntityTracker
{
    /// <summary>返回应对外暴露的实体实例（可能是已跟踪的同主键实例）。</summary>
    public static object Track(DbContext context, IEntityType entityType, object entity)
    {
        var primaryKey = entityType.FindPrimaryKey();
        if (primaryKey is null || primaryKey.Properties.Any(property => property.PropertyInfo is null))
        {
            // 无键或影子键：无法做标识解析，跳过跟踪。
            return entity;
        }

        var stateManager = context.GetService<IStateManager>();
        var keyValues = primaryKey.Properties.Select(property => property.PropertyInfo!.GetValue(entity)).ToArray();

        var existingEntry = stateManager.TryGetEntry(primaryKey, keyValues);
        if (existingEntry is not null)
        {
            return existingEntry.Entity;
        }

        var entry = context.Entry(entity);
        if (entry.State == EntityState.Detached)
        {
            entry.State = EntityState.Unchanged;
        }

        return entity;
    }
}
