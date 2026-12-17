using Microsoft.Data.Sqlite;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 记录 SqlSugar 对「集合运算 + 上方步骤」的 SQL 形状：
/// <c>Union(q1, q2)</c> 得到 <c>SELECT ... UNION SELECT ...</c>；在其上再 <c>Where</c> 时，
/// SqlSugar 会把整个集合运算**包成子查询**（<c>SELECT * FROM (...) unionTable WHERE ...</c>），语义正确。
/// 这是 <c>SqlSugarQueryEngine</c> 支持「集合运算上方步骤」的依据。
/// </summary>
public class SqlSugarSetOperationSqlShapeTests
{
    [Fact]
    public void Union后接Where_SqlSugar包成子查询()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-setop-{Guid.NewGuid():N}.db");
        try
        {
            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = global::SqlSugar.DbType.Sqlite,
                IsAutoCloseConnection = true
            });

            var union = client.Union(
                client.Queryable<NaviUser>().Where(user => user.Id < 10),
                client.Queryable<NaviUser>().Where(user => user.Id > 0));
            var unionSql = union.ToSqlString();
            Assert.Contains("UNION", unionSql, StringComparison.OrdinalIgnoreCase);

            var whereSql = union.Where(user => user.Id == 1).ToSqlString();
            // 集合运算被包成子查询（别名 unionTable），Where 作用于外层 —— 语义正确。
            Assert.Contains("unionTable", whereSql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("WHERE", whereSql, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }
}
