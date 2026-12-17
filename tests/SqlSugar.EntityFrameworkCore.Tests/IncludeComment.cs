using System.ComponentModel.DataAnnotations.Schema;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>Include 测试：孙实体（ThenInclude 链）。</summary>
[Table("inc_comments")]
public class IncludeComment
{
    public int Id { get; set; }

    public int PostId { get; set; }

    public string Text { get; set; } = string.Empty;
}
