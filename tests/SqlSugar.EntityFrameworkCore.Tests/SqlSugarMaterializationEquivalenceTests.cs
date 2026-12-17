using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// SqlSugar 两条物化路径（<c>ToListAsync</c> vs <c>GetAsyncEnumerable</c>）在同一查询上结果等价，
/// 且与 EF 的物化结果一致。
/// </summary>
/// <remarks>
/// 背景：Provider 的 <c>AsAsyncEnumerable</c> 曾尝试改成“真流式”（底层换 <c>GetAsyncEnumerable</c>），
/// 端到端集成测试变红后回退。本用例把“两条物化路径本身等价”钉住，供后续定位真正原因时作为参照。
/// 原用例位于宿主集成测试，迁入后 provider 契约不再依赖宿主模型。
/// </remarks>
public class SqlSugarMaterializationEquivalenceTests
{
    [Fact]
    public async Task 两条物化路径_同查询结果等价()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-mat-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<WideModelDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        try
        {
            using var context = new WideModelDbContext(options);
            context.Database.EnsureCreated();

            var tenantId = Guid.NewGuid();
            context.Orders.AddRange(
                new WideOrder { TenantId = tenantId, Code = "A", CreatedAt = DateTime.UtcNow },
                new WideOrder { TenantId = tenantId, Code = "B", CreatedAt = DateTime.UtcNow },
                new WideOrder { TenantId = tenantId, Code = "C", CreatedAt = DateTime.UtcNow });
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);

            var client = context.GetService<SqlSugarClientProvider>().Client;

            var listRows = await client.Queryable<WideOrder>()
                .Where(o => o.TenantId == tenantId)
                .ToListAsync(TestContext.Current.CancellationToken);

            var streamed = new List<WideOrder>();
            await foreach (var row in client.Queryable<WideOrder>()
                               .Where(o => o.TenantId == tenantId)
                               .GetAsyncEnumerable())
            {
                streamed.Add(row);
            }

            var efRows = await context.Orders.AsNoTracking()
                .Where(o => o.TenantId == tenantId)
                .ToListAsync(TestContext.Current.CancellationToken);

            static string Snapshot(WideOrder row) => $"{row.Id}|{row.TenantId}|{row.Code}";

            var expected = efRows.Select(Snapshot).OrderBy(text => text, StringComparer.Ordinal).ToArray();
            Assert.Equal(expected, listRows.Select(Snapshot).OrderBy(text => text, StringComparer.Ordinal).ToArray());
            Assert.Equal(expected, streamed.Select(Snapshot).OrderBy(text => text, StringComparer.Ordinal).ToArray());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
