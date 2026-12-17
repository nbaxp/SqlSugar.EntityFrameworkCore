namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 宽模型 EnsureCreated 用：复合主键 + 外键。
/// </summary>
public class WideOrderItem
{
    public int OrderId { get; set; }

    public int LineNo { get; set; }

    public string Product { get; set; } = string.Empty;

    public WideOrder? Order { get; set; }
}
