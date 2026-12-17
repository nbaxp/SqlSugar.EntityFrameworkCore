using System.ComponentModel.DataAnnotations.Schema;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>写入测试实体：映射表名/列名 + 并发令牌。</summary>
[Table("tracked_users")]
public class TrackedUser
{
    public int Id { get; set; }

    [Column("user_name")]
    public string Name { get; set; } = string.Empty;

    public int Age { get; set; }

    /// <summary>乐观并发令牌（由 SaveChanges 的 WHERE 条件校验）。</summary>
    public int Version { get; set; }
}
