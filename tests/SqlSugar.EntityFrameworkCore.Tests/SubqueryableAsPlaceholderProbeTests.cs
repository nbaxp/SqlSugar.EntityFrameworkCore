using Microsoft.Data.Sqlite;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>主查询实体（用于子查询 AS 探针的主表）。</summary>
public class SubqueryAsMainEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

/// <summary>子查询目标实体（默认表名 = 类型名）。</summary>
public class SubqueryAsProbeEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// 【探针】验证 <c>SqlFunc.Subqueryable&lt;T&gt;().AS(string)</c> 在当前 SqlSugar 版本**真实生效**：
/// 表达式树里链式调用 AS 后，生成的子查询 SQL 使用 AS 指定的表名，而非 CLR 类型默认表名。
/// <para>
/// 源码误导：<c>Subquerable.cs</c> 里 <c>AS(string)</c> 方法体为 <c>return this;</c> 看似占位桩，
/// 但 SqlSugar 的表达式解析器在 SQL 生成阶段直接识别 <c>AS</c> 方法调用并改写表名，
/// 绕过方法体本身。因此 <c>Subqueryable&lt;T&gt;.AS</c> 与 <c>ISugarQueryable&lt;T&gt;.AS</c> 同样可用。
/// </para>
/// <para>
/// 影响：AS 方案对"一库多上下文 + 前缀建表"的子查询路径（Any 谓词下推、GroupJoin 标量子查询）
/// 同样成立——前缀表名可通过 AS 显式指定到子查询。
/// </para>
/// </summary>
public class SubqueryableAsPlaceholderProbeTests
{
    /// <summary>
    /// 子查询路径下 <c>Subqueryable&lt;T&gt;.AS(name)</c> 真实生效：
    /// 表达式树里链式调用 AS 后，生成的子查询 SQL 使用 AS 指定的表名。
    /// </summary>
    [Fact]
    public void Subqueryable_AS_真实生效_子查询使用AS指定表名()
    {
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(Path.GetTempPath(), $"wta-subquery-as-{Guid.NewGuid():N}.db");
        try
        {
            // 建三张物理表：主表 + 子查询默认表（空）+ AS 目标表（含数据）
            Exec(path, "CREATE TABLE SubqueryAsMainEntity (Id INTEGER PRIMARY KEY, Name TEXT)");
            Exec(path, "CREATE TABLE SubqueryAsProbeEntity (Id INTEGER PRIMARY KEY, Name TEXT)");
            Exec(path, "CREATE TABLE ProbeRenamed (Id INTEGER PRIMARY KEY, Name TEXT)");
            Exec(path, "INSERT INTO SubqueryAsMainEntity (Id, Name) VALUES (1, 'main')");
            Exec(path, "INSERT INTO ProbeRenamed (Id, Name) VALUES (1, 'sub')");

            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={path}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
            });

            string? capturedSql = null;
            client.Aop.OnLogExecuting = (sql, _) => capturedSql = sql;

            // 在表达式树里使用 Subqueryable + AS：让 SqlSugar 解析时识别
            // AS 生效：子查询走 ProbeRenamed（含数据）→ 主表行被保留
            // AS 不生效：子查询走 SubqueryAsProbeEntity（空）→ 主表行被过滤掉
            var result = client.Queryable<SubqueryAsMainEntity>()
                .Where(m => SqlFunc.Subqueryable<SubqueryAsProbeEntity>()
                    .AS("ProbeRenamed")
                    .Where(s => s.Id == m.Id)
                    .Any())
                .ToList();

            Assert.NotNull(capturedSql);

            // AS 真实生效 → 子查询 SQL 使用 AS 指定的表名 ProbeRenamed
            Assert.True(capturedSql.Contains("ProbeRenamed"),
                $"AS 应生效，SQL 应含 AS 目标表名 ProbeRenamed。实际 SQL: {capturedSql}");
            Assert.True(!capturedSql.Contains("SubqueryAsProbeEntity"),
                $"AS 生效后 SQL 不应出现默认表名 SubqueryAsProbeEntity。实际 SQL: {capturedSql}");

            // 行为佐证：子查询命中 ProbeRenamed（含数据）→ Any=true → 主表行被保留
            Assert.Single(result);
            Assert.Equal(1, result[0].Id);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    /// <summary>
    /// 对照用例：主查询路径下 <c>Queryable&lt;T&gt;.AS(string)</c> 真实生效——
    /// 调用后查询实际命中 AS 指定的物理表，生成 SQL 中也带 AS 表名。
    /// </summary>
    [Fact]
    public void Queryable_AS_对照_主查询路径真实生效()
    {
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(Path.GetTempPath(), $"wta-queryable-as-{Guid.NewGuid():N}.db");
        try
        {
            // 默认表（按类型名）+ AS 目标表（含数据）
            Exec(path, "CREATE TABLE SubqueryAsProbeEntity (Id INTEGER PRIMARY KEY, Name TEXT)");
            Exec(path, "CREATE TABLE ProbeRenamed (Id INTEGER PRIMARY KEY, Name TEXT)");
            Exec(path, "INSERT INTO ProbeRenamed (Id, Name) VALUES (1, 'hit')");

            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={path}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
            });

            string? capturedSql = null;
            client.Aop.OnLogExecuting = (sql, _) => capturedSql = sql;

            var result = client.Queryable<SubqueryAsProbeEntity>().AS("ProbeRenamed").ToList();

            // 主查询 AS 生效 → 命中 ProbeRenamed 的数据
            Assert.Single(result);
            Assert.Equal(1, result[0].Id);
            Assert.Equal("hit", result[0].Name);

            Assert.NotNull(capturedSql);
            Assert.Contains("ProbeRenamed", capturedSql);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static void Exec(string path, string sql)
    {
        using var client = new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
        });
        client.Ado.ExecuteCommand(sql);
    }
}
