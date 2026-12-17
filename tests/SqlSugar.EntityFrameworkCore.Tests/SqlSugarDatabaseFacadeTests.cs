using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 面向宿主仓 backend 实际用法的 API 面回归：
/// - <c>Database.ProviderName</c>：backend 的 <c>DbContextExtensions.NewGuid()</c> 靠它区分 SQL Server（顺序 GUID）
///   与其它库（<c>Guid.CreateVersion7()</c>），必须**非空且不抛异常**。
/// - <c>ChangeTracker.Clear()</c>：backend <c>EfRepository</c> 在用。
/// - <c>Entry(entity).State</c>：backend 多处读取，必须与 EF 一致。
/// </summary>
public class SqlSugarDatabaseFacadeTests
{
    [Fact]
    public async Task Database_ProviderName_非空且并非sqlserver()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var providerName = context.Database.ProviderName;

        Assert.False(string.IsNullOrEmpty(providerName));
        Assert.NotEqual("sqlserver", providerName!.ToLowerInvariant());

        // backend NewGuid()：非 sqlserver 分支返回 Guid.CreateVersion7()（非空）
        Assert.NotEqual(Guid.Empty, Guid.CreateVersion7());
    }

    [Fact]
    public async Task ChangeTracker_Clear_后重新查询仍可跟踪()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var user = await context.Users.SingleAsync(item => item.Id == 1);
        Assert.Equal(EntityState.Unchanged, context.Entry(user).State);

        context.ChangeTracker.Clear();
        Assert.Empty(context.ChangeTracker.Entries());

        var again = await context.Users.SingleAsync(item => item.Id == 1);
        Assert.Equal(EntityState.Unchanged, context.Entry(again).State);

        again.Age += 1;
        Assert.Equal(EntityState.Modified, context.Entry(again).State);
        Assert.Equal(1, await context.SaveChangesAsync());
    }

    [Fact]
    public async Task Entry_状态与修改检测一致()
    {
        using var database = new SqlSugarTestDatabase();
        await using var context = database.CreateContext();

        var added = new TestUser { Id = 10, Name = "New", Age = 1 };
        context.Users.Add(added);
        Assert.Equal(EntityState.Added, context.Entry(added).State);

        // EF 语义：新增后移除 → Detached（不是 Deleted）
        context.Users.Remove(added);
        Assert.Equal(EntityState.Detached, context.Entry(added).State);

        var existing = await context.Users.SingleAsync(item => item.Id == 1);
        Assert.Equal(EntityState.Unchanged, context.Entry(existing).State);

        context.Users.Remove(existing);
        Assert.Equal(EntityState.Deleted, context.Entry(existing).State);
    }
}
