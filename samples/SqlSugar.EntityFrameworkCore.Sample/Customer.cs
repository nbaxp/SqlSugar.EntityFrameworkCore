namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>示例实体：客户，与 Order 构成一对多，供 Include 演示。</summary>
public class Customer : EntityBase, IAudited
{
    /// <summary>客户名（同租户内唯一）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>订单集合。</summary>
    public List<Order> Orders { get; set; } = [];

    /// <inheritdoc />
    public string? CreatedBy { get; set; }

    /// <inheritdoc />
    public string? UpdatedBy { get; set; }
}
