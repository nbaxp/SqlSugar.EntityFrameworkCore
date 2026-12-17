using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 锚点用例（纯 SqlSugar，不经 Provider）：证明 SqlSugar 原生支持"删除条件里用子查询"，
/// 即 <c>Deleteable&lt;T&gt;().Where(x =&gt; !SqlFunc.Subqueryable&lt;U&gt;().Where(...).Any())</c> → NOT EXISTS。
/// 用途：把"SqlSugar 不支持"这一说法排除掉，并作为后续 Provider 修复的对照基准。
/// </summary>
public class SqlSugarNativeSubqueryDeleteTests
{
    [Fact]
    public void 纯SqlSugar_Deleteable_子查询NOT_EXISTS()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-native-{Guid.NewGuid():N}.db");
        try
        {
            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true
            });

            client.Ado.ExecuteCommand("CREATE TABLE Parent (Id INTEGER PRIMARY KEY, TenantId INTEGER)");
            client.Ado.ExecuteCommand("CREATE TABLE Child (Id INTEGER PRIMARY KEY, ParentId INTEGER, TenantId INTEGER)");
            client.Ado.ExecuteCommand("INSERT INTO Parent (Id, TenantId) VALUES (1, 1)");
            client.Ado.ExecuteCommand("INSERT INTO Child (Id, ParentId, TenantId) VALUES (1, 1, 1)");   // 有父
            client.Ado.ExecuteCommand("INSERT INTO Child (Id, ParentId, TenantId) VALUES (2, 999, 1)"); // 孤儿

            var affected = client.Deleteable<Child>()
                .Where(child => !SqlFunc.Subqueryable<Parent>()
                    .Where(parent => parent.Id == child.ParentId && parent.TenantId == child.TenantId)
                    .Any())
                .ExecuteCommand();

            // 只删掉孤儿（Id=2）
            Assert.Equal(1, affected);
            Assert.Equal("1", client.Ado.GetString("SELECT Id FROM Child"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    [Fact]
    public void Provider后处理不破坏子查询结构()
    {
        // 编译器生成的目标结构
        System.Linq.Expressions.Expression<Func<Child, bool>> reference =
            child => !SqlFunc.Subqueryable<Parent>()
                .Where(parent => parent.Id == child.ParentId)
                .Any();

        var parameter = System.Linq.Expressions.Expression.Parameter(typeof(Child), "it");
        var body = new SqlSugar.EntityFrameworkCore.Query.Internal.ParameterRebinder([reference.Parameters[0]], [parameter]).Visit(reference.Body)!;
        body = SqlSugar.EntityFrameworkCore.Query.Internal.EfPropertyRewriter.Rewrite(body);
        body = SqlSugar.EntityFrameworkCore.Query.Internal.SqlSugarExpressionEvaluator.Evaluate(body, parameter);

        var text = body.ToString();
        Assert.Contains("Subqueryable", text);
        Assert.Contains(".Any()", text);
    }

    private class Parent
    {
        public int Id { get; set; }

        public int TenantId { get; set; }
    }

    private class Child
    {
        public int Id { get; set; }

        public int ParentId { get; set; }

        public int TenantId { get; set; }
    }
}
