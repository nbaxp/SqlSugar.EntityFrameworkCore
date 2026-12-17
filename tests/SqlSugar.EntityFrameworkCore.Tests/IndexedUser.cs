using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>索引与必填（IsRequired/[Required]）映射测试实体。</summary>
[Table("indexed_users")]
public class IndexedUser
{
    public int Id { get; set; }

    public int TenantId { get; set; }

    [MaxLength(32)]
    public string Code { get; set; } = string.Empty;

    [Required]
    [MaxLength(20)]
    public string? Nickname { get; set; }
}
