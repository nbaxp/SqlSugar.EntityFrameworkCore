using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Update;

namespace SqlSugar.EntityFrameworkCore.Update;

/// <summary>
/// 按外键依赖对变更条目排序。
/// </summary>
/// <remarks>
/// EF 把 <see cref="IUpdateEntry" /> 列表交给 Provider 时**不保证依赖顺序**（关系型 Provider 是在
/// <c>CommandBatchPreparer</c> 里自己排序的）。而本 Provider 的主键由数据库生成（自增），
/// 若先写子实体再写父实体，子实体的外键只能落成 CLR 默认值（0），
/// 造成静默的数据错位（实测：backend 种子数据里 用户-角色 关联外键写成 0，接口因此 401）。
/// 这里做一次稳定拓扑排序：
/// <list type="bullet">
///   <item>Added / Modified：被依赖的父实体在前；</item>
///   <item>Deleted：依赖方（子实体）在前，避免外键约束失败。</item>
/// </list>
/// </remarks>
internal static class UpdateEntryOrderer
{
    /// <summary>返回按依赖重排后的条目列表（无法判定时保持 EF 原本的相对顺序）。</summary>
    public static IReadOnlyList<IUpdateEntry> Order(IList<IUpdateEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count < 2)
        {
            return AsReadOnly(entries);
        }

        var dependencies = BuildDependencies(entries);
        if (dependencies.Count == 0)
        {
            return AsReadOnly(entries);
        }

        return StableTopologicalSort(entries, dependencies);
    }

    private static IReadOnlyList<IUpdateEntry> AsReadOnly(IList<IUpdateEntry> entries)
        => entries as IReadOnlyList<IUpdateEntry> ?? [.. entries];

    /// <summary>前置依赖表：entry → 必须先于它写入的条目集合。</summary>
    private static Dictionary<IUpdateEntry, List<IUpdateEntry>> BuildDependencies(IList<IUpdateEntry> entries)
    {
        var dependencies = new Dictionary<IUpdateEntry, List<IUpdateEntry>>(ReferenceEqualityComparer.Instance);

        foreach (var entry in entries)
        {
            if (entry.EntityState is not (EntityState.Added or EntityState.Deleted))
            {
                continue;
            }

            foreach (var foreignKey in entry.EntityType.GetForeignKeys())
            {
                var principal = FindPrincipal(entries, entry, foreignKey);
                if (principal is null || ReferenceEquals(principal, entry))
                {
                    continue;
                }

                // Added：父在前（父 → 子）；Deleted：子在前（子 → 父）
                var (before, after) = entry.EntityState == EntityState.Added
                    ? (principal, entry)
                    : (entry, principal);

                if (!dependencies.TryGetValue(after, out var requires))
                {
                    requires = [];
                    dependencies[after] = requires;
                }

                if (!requires.Contains(before))
                {
                    requires.Add(before);
                }
            }
        }

        // 先改后删（与 EF 一致）：Deletion 依赖同批次的 Modification。
        // 否则“把子节点外键置空（Modified）+ 删父节点（Deleted）”会因 DELETE 先执行而撞外键
        // （以前有 DB 级 ON DELETE SET NULL 兜底，自引用外键改成 ClientSetNull 后就暴露了）。
        var modifiedEntries = entries.Where(entry => entry.EntityState == EntityState.Modified).ToList();
        if (modifiedEntries.Count > 0)
        {
            foreach (var deleted in entries.Where(entry => entry.EntityState == EntityState.Deleted))
            {
                if (!dependencies.TryGetValue(deleted, out var requires))
                {
                    requires = [];
                    dependencies[deleted] = requires;
                }

                foreach (var modified in modifiedEntries)
                {
                    if (!requires.Contains(modified))
                    {
                        requires.Add(modified);
                    }
                }
            }
        }

        return dependencies;
    }

    /// <summary>在同批次中查找该外键指向的父实体条目（按外键当前值 == 父实体键值匹配，含临时值）。</summary>
    private static IUpdateEntry? FindPrincipal(IList<IUpdateEntry> entries, IUpdateEntry entry, IForeignKey foreignKey)
    {
        var useOriginal = entry.EntityState == EntityState.Deleted;
        var values = new object?[foreignKey.Properties.Count];
        for (var index = 0; index < foreignKey.Properties.Count; index++)
        {
            values[index] = ReadKeyValue(entry, foreignKey.Properties[index], useOriginal);
            if (values[index] is null)
            {
                // 可空外键未赋值：不构成依赖
                return null;
            }
        }

        foreach (var candidate in entries)
        {
            if (ReferenceEquals(candidate, entry) || candidate.EntityState == EntityState.Deleted)
            {
                continue;
            }

            if (!candidate.EntityType.IsAssignableFrom(foreignKey.PrincipalEntityType)
                && !foreignKey.PrincipalEntityType.IsAssignableFrom(candidate.EntityType))
            {
                continue;
            }

            var matches = true;
            for (var index = 0; index < foreignKey.PrincipalKey.Properties.Count; index++)
            {
                var expected = ReadKeyValue(candidate, foreignKey.PrincipalKey.Properties[index], useOriginal: false);
                if (!Equals(expected, values[index]))
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return candidate;
            }
        }

        return null;
    }

    private static object? ReadKeyValue(IUpdateEntry entry, IProperty property, bool useOriginal)
        => useOriginal ? entry.GetOriginalValue(property) : entry.GetCurrentValue(property);

    /// <summary>稳定拓扑排序：每一步在“可写入”的条目中挑最早出现的一个，保持 EF 原有相对顺序。</summary>
    private static List<IUpdateEntry> StableTopologicalSort(
        IList<IUpdateEntry> entries,
        Dictionary<IUpdateEntry, List<IUpdateEntry>> dependencies)
    {
        var ordered = new List<IUpdateEntry>(entries.Count);
        var placed = new HashSet<IUpdateEntry>(ReferenceEqualityComparer.Instance);
        var remaining = new List<IUpdateEntry>(entries);

        while (remaining.Count > 0)
        {
            var picked = -1;
            for (var index = 0; index < remaining.Count; index++)
            {
                var candidate = remaining[index];
                // 依赖项必定来自本批次（FindPrincipal 只在 entries 里找），故“已写入”即为满足
                if (!dependencies.TryGetValue(candidate, out var requires)
                    || requires.All(placed.Contains))
                {
                    picked = index;
                    break;
                }
            }

            if (picked < 0)
            {
                // 存在环（自引用等）：按剩余条目的原顺序追加，避免死循环
                ordered.AddRange(remaining);
                break;
            }

            var entry = remaining[picked];
            remaining.RemoveAt(picked);
            ordered.Add(entry);
            placed.Add(entry);
        }

        return ordered;
    }
}
