using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;

using SqlSugar.EntityFrameworkCore.SpecificationTests.TestUtilities;

namespace SqlSugar.EntityFrameworkCore.SpecificationTests;

/// <summary>
/// 官方 Specification Tests：组合主键端到端（官方基类共 3 个用例），
/// 用于验证 Provider 已能跑通官方测试基座（TestStore / Fixture / 断言体系）。
/// </summary>
public class CompositeKeyEndToEndSqlSugarTest
    : CompositeKeyEndToEndTestBase<CompositeKeyEndToEndSqlSugarTest.CompositeKeyEndToEndSqlSugarFixture>
{
    public CompositeKeyEndToEndSqlSugarTest(CompositeKeyEndToEndSqlSugarFixture fixture)
        : base(fixture)
    {
    }

    public class CompositeKeyEndToEndSqlSugarFixture : CompositeKeyEndToEndFixtureBase
    {
        protected override ITestStoreFactory TestStoreFactory => SqlSugarTestStoreFactory.Instance;
    }
}
