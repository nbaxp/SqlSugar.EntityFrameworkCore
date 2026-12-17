using System.ComponentModel.DataAnnotations.Schema;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>Include 测试：子实体（多对一引用导航 + 自身软删过滤器）。</summary>
[Table("inc_posts")]
public class IncludePost
{
    public int Id { get; set; }

    public int BlogId { get; set; }

    public string Title { get; set; } = string.Empty;

    public bool IsDeleted { get; set; }

    public IncludeBlog? Blog { get; set; }

    public ICollection<IncludeComment> Comments { get; set; } = [];
}
