namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>示例实体：订单。</summary>
public class Order : EntityBase, IAudited
{
    /// <summary>订单号（同租户内唯一 + 最大长度）。</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>金额（decimal(18,2)）。</summary>
    public decimal Amount { get; set; }

    /// <summary>订单状态（枚举存字符串）。</summary>
    public OrderStatus Status { get; set; }

    /// <summary>客户外键，供 Include 导航加载演示。</summary>
    public Guid CustomerId { get; set; }

    /// <summary>客户导航属性。</summary>
    public Customer Customer { get; set; } = null!;

    /// <inheritdoc />
    public string? CreatedBy { get; set; }

    /// <inheritdoc />
    public string? UpdatedBy { get; set; }
}
