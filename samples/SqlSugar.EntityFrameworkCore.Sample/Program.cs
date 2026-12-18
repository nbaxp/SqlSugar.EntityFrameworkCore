using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

using SqlSugar;
using SqlSugar.EntityFrameworkCore;
using SqlSugar.EntityFrameworkCore.Sample;

// 示例默认用 SQLite 临时文件跑通；真实使用改成目标库的 DbType + 连接串即可
// （如 SAMPLE_DBTYPE=dm / kdbndp / oscar，配合对应连接串）。
var dbType = Enum.TryParse<DbType>(Environment.GetEnvironmentVariable("SAMPLE_DBTYPE"), ignoreCase: true, out var parsed)
    ? parsed
    : DbType.Sqlite;
var connectionString = Environment.GetEnvironmentVariable("SAMPLE_CONNECTION")
    ?? $"Data Source={Path.Combine(Path.GetTempPath(), "sqlsugar-sample.db")}";

// ① 注册配置：对齐宿主 Extensions.AddDbContext —— DI 注册、开发态选项、按 Order 排序的拦截器链。
var services = new ServiceCollection();
services.AddScoped<SampleAuditInterceptor>();
services.AddDbContext<SampleDbContext>((serviceProvider, optionsBuilder) =>
{
    optionsBuilder
        .UseSqlSugar(connectionString, dbType)
        .EnableSensitiveDataLogging()
        .EnableDetailedErrors();

    var interceptors = serviceProvider
        .GetServices<SampleAuditInterceptor>()
        .OrderBy(interceptor => interceptor.Order)
        .Cast<IInterceptor>()
        .ToArray();
    optionsBuilder.AddInterceptors(interceptors);
});

await using var provider = services.BuildServiceProvider();

// ② 启动建库：对齐宿主 DataSeedHostedService —— scope 解析上下文，走 IRelationalDatabaseCreator 建库建表。
await using (var scope = provider.CreateAsyncScope())
{
    var context = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
    // 演示可重复运行：先删库再走 creator 建库链路（否则第二次运行会撞唯一约束）。
    await context.Database.EnsureDeletedAsync();
    var creator = context.GetService<IRelationalDatabaseCreator>();
    Console.WriteLine($"关系型：{context.Database.IsRelational()}，连接串：{context.Database.GetConnectionString()}");

    if (!await creator.ExistsAsync())
    {
        await creator.CreateAsync();
    }
    await creator.CreateTablesAsync();
    Console.WriteLine("建库建表完成");
}

// ③ 运行期：Guid 主键 / 枚举存字符串 / 时间存 UTC、全局过滤器（软删 + 租户）、乐观锁归档、
//    Include（含自引用树与字符串导航名）、审计拦截器、ChangeTracker.Clear、ExecuteSqlRaw、显式事务、ExecuteDelete。
await using (var scope = provider.CreateAsyncScope())
{
    var context = scope.ServiceProvider.GetRequiredService<SampleDbContext>();
    var now = DateTime.UtcNow;
    var otherTenant = Guid.NewGuid();

    var customer = new Customer { Id = Guid.NewGuid(), Name = "示例客户", TenantId = context.TenantId, CreatedAt = now };
    context.Set<Customer>().Add(customer);
    await context.SaveChangesAsync();

    context.Set<Order>().AddRange(
        new Order { Id = Guid.NewGuid(), Code = "A-001", Amount = 99.5m, Status = OrderStatus.Draft, CustomerId = customer.Id, TenantId = context.TenantId, CreatedAt = now },
        new Order { Id = Guid.NewGuid(), Code = "A-002", Amount = 199m, Status = OrderStatus.Paid, CustomerId = customer.Id, TenantId = context.TenantId, CreatedAt = now },
        // 另一租户的数据：默认查询应当看不见（租户过滤器）。
        new Order { Id = Guid.NewGuid(), Code = "B-001", Amount = 5m, Status = OrderStatus.Draft, CustomerId = customer.Id, TenantId = otherTenant, CreatedAt = now });
    await context.SaveChangesAsync();

    var rootCategory = new Category { Id = Guid.NewGuid(), Number = "C-1", Name = "根分类", TenantId = context.TenantId, CreatedAt = now };
    context.Set<Category>().AddRange(
        rootCategory,
        new Category { Id = Guid.NewGuid(), Number = "C-1-1", Name = "子分类", Parent = rootCategory, TenantId = context.TenantId, CreatedAt = now });
    await context.SaveChangesAsync();

    var orders = await context.Set<Order>()
        .AsNoTracking()
        .Include(order => order.Customer)
        .OrderBy(order => order.Code)
        .ToListAsync();
    Console.WriteLine($"默认查询（本租户 + 未软删）：{orders.Count} 条 —— {string.Join(", ", orders.Select(order => $"{order.Code}={order.Amount}/{order.Status}/by={order.UpdatedBy}"))}");

    // 归档：软删 + 乐观锁自增 + 更新时间（本地时间 → 按 UTC 落库）。
    var archived = await context.Set<Order>().SingleAsync(order => order.Code == "A-002");
    archived.IsDeleted = true;
    archived.Version += 1;
    archived.UpdatedAt = DateTime.Now;
    await context.SaveChangesAsync();
    var archivedInDb = await context.Set<Order>().IgnoreQueryFilters().AsNoTracking().SingleAsync(order => order.Code == "A-002");
    Console.WriteLine($"归档后：默认查询 {await context.Set<Order>().CountAsync()} 条，IgnoreQueryFilters {await context.Set<Order>().IgnoreQueryFilters().CountAsync()} 条，" +
                      $"Version={archivedInDb.Version}，UpdatedAt.Kind={archivedInDb.UpdatedAt?.Kind}");

    var trees = await context.Set<Category>().Include(category => category.Children).Where(category => category.ParentId == null).ToListAsync();
    Console.WriteLine($"分类树：{trees.Count} 个根，子节点 {trees[0].Children.Count} 个");

    // 字符串导航名重载：对应宿主按 [ChildOf] 动态 Include(navProp.Name) 的写法
    var treesByString = await context.Set<Category>().Include("Children").Where(category => category.ParentId == null).ToListAsync();
    Console.WriteLine($"字符串 Include 分类树：{treesByString.Count} 个根，子节点 {treesByString[0].Children.Count} 个");

    context.ChangeTracker.Clear();
    Console.WriteLine($"ChangeTracker.Clear 后：{context.ChangeTracker.Entries().Count()} 条被跟踪");

    var affected = await context.Database.ExecuteSqlRawAsync("UPDATE \"orders\" SET Amount = Amount + 1 WHERE Code = {0}", "A-001");
    Console.WriteLine($"ExecuteSqlRaw 影响 {affected} 行");

    await using (var transaction = await context.Database.BeginTransactionAsync())
    {
        context.Set<Order>().Add(new Order { Id = Guid.NewGuid(), Code = "A-003", Amount = 1m, Status = OrderStatus.Draft, CustomerId = customer.Id, TenantId = context.TenantId, CreatedAt = DateTime.UtcNow });
        await context.SaveChangesAsync();
        await transaction.CommitAsync();
    }
    Console.WriteLine($"事务提交后剩余 {await context.Set<Order>().CountAsync()} 条（应为 2）");

    var deleted = await context.Set<Order>().Where(order => order.Code == "A-003").ExecuteDeleteAsync();
    Console.WriteLine($"ExecuteDelete 删除 {deleted} 条，剩余 {await context.Set<Order>().CountAsync()} 条（应为 1）");
}
