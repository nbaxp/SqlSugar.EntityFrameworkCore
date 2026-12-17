using System.ComponentModel.DataAnnotations.Schema;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>值转换测试实体。</summary>
[Table("converted_orders")]
public class ConvertedOrder
{
    public int Id { get; set; }

    /// <summary>枚举：模型配了 HasConversion&lt;string&gt;()，应以字符串存储。</summary>
    public OrderStatus Status { get; set; }

    /// <summary>DateTime：模型配了 UTC 双向转换。</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>可空 DateTime：覆盖“同步写入 + 转换列为 null”的路径。</summary>
    public DateTime? ShippedAt { get; set; }

    /// <summary>decimal：模型配了 HasPrecision(18, 2)。</summary>
    public decimal Amount { get; set; }

    public string Title { get; set; } = string.Empty;
}
