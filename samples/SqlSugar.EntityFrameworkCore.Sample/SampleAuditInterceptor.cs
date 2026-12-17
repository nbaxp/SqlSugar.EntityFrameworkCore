using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SqlSugar.EntityFrameworkCore.Sample;

/// <summary>示例审计拦截器：对齐宿主 BaseOrderedSaveChangesInterceptor + AuditPropertySaveChangesInterceptor。</summary>
public sealed class SampleAuditInterceptor : SaveChangesInterceptor
{
    public int Order => int.MinValue + 300;

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        FillAuditFields(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        FillAuditFields(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void FillAuditFields(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        var now = DateTime.UtcNow;
        foreach (var entry in context.ChangeTracker.Entries<IAudited>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
            {
                continue;
            }

            if (entry.State == EntityState.Added)
            {
                entry.Entity.CreatedBy = "sample";
            }
            entry.Entity.UpdatedBy = "sample";
        }
    }
}
