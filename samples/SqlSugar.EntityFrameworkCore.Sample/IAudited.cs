namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>审计字段契约，对齐宿主的 IAuditedEntity：由 SaveChanges 拦截器填充。</summary>
public interface IAudited
{
    string? CreatedBy { get; set; }

    string? UpdatedBy { get; set; }
}
