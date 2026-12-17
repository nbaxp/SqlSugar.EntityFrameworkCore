namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 宽模型 EnsureCreated 用：自增主键 + 唯一索引 + 精度 + 枚举 + 不限长文本。
/// </summary>
public class WideOrder
{
    public int Id { get; set; }

    public Guid TenantId { get; set; }

    public string Code { get; set; } = string.Empty;

    public string? Note { get; set; }

    public decimal Amount { get; set; }

    public OrderStatus Status { get; set; }

    public DateTime CreatedAt { get; set; }

    public List<WideOrderItem> Items { get; set; } = [];

    public List<WideAudit> Audits { get; set; } = [];
}
