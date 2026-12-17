using Microsoft.EntityFrameworkCore.TestUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace SqlSugar.EntityFrameworkCore.SpecificationTests.TestUtilities;

/// <summary>官方 Specification Tests 的 store 工厂（对应 <c>InMemoryTestStoreFactory</c>）。</summary>
public class SqlSugarTestStoreFactory : ITestStoreFactory
{
    public static SqlSugarTestStoreFactory Instance { get; } = new();

    protected SqlSugarTestStoreFactory()
    {
    }

    public TestStore Create(string storeName) => SqlSugarTestStore.Create(storeName);

    public TestStore GetOrCreate(string storeName) => SqlSugarTestStore.GetOrCreate(storeName);

    public IServiceCollection AddProviderServices(IServiceCollection serviceCollection)
        => serviceCollection.AddEntityFrameworkSqlSugar()
            .AddSingleton<TestStoreIndex>();

    public ListLoggerFactory CreateListLoggerFactory(Func<string, bool> shouldLogCategory)
        => new(shouldLogCategory);
}
