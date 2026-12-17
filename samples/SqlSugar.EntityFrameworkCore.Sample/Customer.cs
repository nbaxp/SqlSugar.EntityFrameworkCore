namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>示例实体：客户，与 Order 构成一对多，供 Include 演示。</summary>
public class Customer
{
    /// <summary>主键（自增）。</summary>
    public int Id { get; set; }

    /// <summary>客户名（唯一）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>订单集合。</summary>
    public List<Order> Orders { get; set; } = [];
}
