using System.ComponentModel.DataAnnotations.Schema;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>通过 CLR 特性声明映射的实体。</summary>
[Table("mapped_users")]
public class MappedUser
{
    [Column("user_id")]
    public int Id { get; set; }

    [Column("user_name")]
    public string Name { get; set; } = string.Empty;
}
