namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>示例实体：订单。</summary>
public class Order
{
    /// <summary>主键（自增）。</summary>
    public int Id { get; set; }

    /// <summary>订单号（唯一索引 + 最大长度）。</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>金额。</summary>
    public decimal Amount { get; set; }

    /// <summary>创建时间。</summary>
    public DateTime CreatedAt { get; set; }
}
