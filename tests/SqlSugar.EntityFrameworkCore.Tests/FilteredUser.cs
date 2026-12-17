using System.ComponentModel.DataAnnotations.Schema;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>全局查询过滤器测试实体（软删 + 租户）。</summary>
[Table("filtered_users")]
public class FilteredUser
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }

    public int TenantId { get; set; }
}
