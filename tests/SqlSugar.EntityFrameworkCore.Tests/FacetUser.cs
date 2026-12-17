using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>列属性（可空性 / 长度）映射测试实体。</summary>
[Table("facet_users")]
public class FacetUser
{
    public int Id { get; set; }

    [MaxLength(50)]
    public string? Nickname { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>显式不限长（HasMaxLength(-1)）：应映射为无长度的文本类型。</summary>
    public string? Bio { get; set; }
}
