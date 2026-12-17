namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>审计字段契约，对齐宿主的 IAuditedEntity：由 SaveChanges 拦截器填充。</summary>
public interface IAudited
{
    string? CreatedBy { get; set; }

    string? UpdatedBy { get; set; }
}

/// <summary>示例实体：订单。</summary>
public class Order : IAudited
{
    /// <summary>主键（自增）。</summary>
    public int Id { get; set; }

    /// <summary>订单号（唯一索引 + 最大长度）。</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>金额。</summary>
    public decimal Amount { get; set; }

    /// <summary>创建时间。</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>客户外键，供 Include 导航加载演示。</summary>
    public int CustomerId { get; set; }

    /// <summary>客户导航属性。</summary>
    public Customer Customer { get; set; } = null!;

    /// <inheritdoc />
    public string? CreatedBy { get; set; }

    /// <inheritdoc />
    public string? UpdatedBy { get; set; }
}
