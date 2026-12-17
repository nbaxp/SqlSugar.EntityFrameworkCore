namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 宽模型 EnsureCreated 用：自增主键 + 可空列 + 不限长文本 + 外键。
/// </summary>
public class WideAudit
{
    public int Id { get; set; }

    public int OrderId { get; set; }

    public string? Message { get; set; }

    public WideOrder? Order { get; set; }
}
