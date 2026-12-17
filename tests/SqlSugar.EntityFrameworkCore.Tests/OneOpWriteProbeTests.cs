namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 写入机制探针用的实体（供 <see cref="SqlSugarInsertEnumCoercionProbeTests" />）。
/// 枚举列（无显式长度）→ 说明 SqlSugar 默认把枚举写成数字，而 <c>MoreSettings.TableEnumIsString=true</c> 时写成字符串。
/// </summary>
public class OneOpRow
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public OrderStatus Status { get; set; }

    public decimal Amount { get; set; }

    public DateTime CreatedAt { get; set; }
}
