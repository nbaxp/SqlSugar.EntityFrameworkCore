using System.ComponentModel.DataAnnotations.Schema;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>Include 测试：父实体（一对多集合导航）。</summary>
[Table("inc_blogs")]
public class IncludeBlog
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public ICollection<IncludePost> Posts { get; set; } = [];
}
