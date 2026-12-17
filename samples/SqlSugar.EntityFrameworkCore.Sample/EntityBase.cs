namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>
/// 实体共用基类，对齐宿主 <c>BaseEntity + ITenantEntity + IVersionEntity + ISoftDeleteEntity</c>：
/// Guid 主键（ValueGeneratedNever）、租户、乐观锁版本号、软删、审计时间。
/// </summary>
public abstract class EntityBase
{
    /// <summary>主键（应用侧生成，非自增——与宿主一致）。</summary>
    public Guid Id { get; set; }

    /// <summary>租户（租户过滤器比较列）。</summary>
    public Guid TenantId { get; set; }

    /// <summary>乐观锁版本号（并发令牌）。</summary>
    public int Version { get; set; }

    /// <summary>软删标记（软删过滤器比较列）。</summary>
    public bool IsDeleted { get; set; }

    /// <summary>创建时间（UTC 存储）。</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>更新时间（UTC 存储，可空）。</summary>
    public DateTime? UpdatedAt { get; set; }
}
