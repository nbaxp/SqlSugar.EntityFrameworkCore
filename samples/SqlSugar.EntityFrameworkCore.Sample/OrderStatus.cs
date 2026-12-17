namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>订单状态：枚举在库里存字符串（对齐宿主“所有枚举 HasConversion&lt;string&gt;”的约定）。</summary>
public enum OrderStatus
{
    Draft = 0,
    Paid = 1,
    Shipped = 2
}
