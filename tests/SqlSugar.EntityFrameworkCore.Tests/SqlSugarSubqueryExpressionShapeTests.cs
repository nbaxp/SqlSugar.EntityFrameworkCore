using System.Linq.Expressions;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

using SqlSugar;
using SqlSugar.EntityFrameworkCore.Query.Internal;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 回归：Provider 重写器产出的子查询表达式必须与编译器生成的官方写法**结构一致**
/// ——尤其 <c>.Where(...)</c> 的参数必须是**裸 Lambda**，而不是被 <c>Quote</c> 包装。
/// 否则 SqlSugar 的 <c>SubWhere.GetValue</c> 会因 <c>(argExp as LambdaExpression)</c> 为 null 而抛 NRE。
/// （重写器原先选了 <c>Subqueryable&lt;T&gt;.Where(Expression)</c> 重载并手动 <c>Expression.Quote</c>，
/// 而编译器给官方写法选的是 <c>Where(Func&lt;T,bool&gt;)</c> 重载、参数是裸 Lambda。）
/// </summary>
public class SqlSugarSubqueryExpressionShapeTests
{
    [Fact]
    public void 重写产物_在真实client上与官方写法一样生成NOT_EXISTS()
    {
        WithDatabase((context, client) =>
        {
            Expression<Func<AbChild, bool>> official =
                child => !SqlFunc.Subqueryable<AbParent>()
                    .Where(parent => parent.Id == child.ParentId && parent.TenantId == child.TenantId)
                    .Any();

            Expression<Func<AbChild, bool>> efForm =
                child => !context.Set<AbParent>()
                    .Any(parent => parent.Id == child.ParentId && parent.TenantId == child.TenantId);
            var rewritten = (Expression<Func<AbChild, bool>>)SqlSugarSubqueryRewriter.Rewrite(efForm, context);

            var officialSql = client.Deleteable<AbChild>().Where(official).ToSqlString();
            var rewrittenSql = client.Deleteable<AbChild>().Where(rewritten).ToSqlString();

            Assert.Contains("NOT(EXISTS", officialSql);
            Assert.Contains("NOT(EXISTS", rewrittenSql);

            // 结构一致性：`.Where(...)` 的参数是裸 Lambda（无 Quote 包装）
            var rewrittenWhere = (Expression<Func<AbChild, bool>>)rewritten;
            var anyCall = (MethodCallExpression)((UnaryExpression)rewrittenWhere.Body).Operand;
            var whereCall = (MethodCallExpression)anyCall.Object!;
            Assert.IsAssignableFrom<LambdaExpression>(whereCall.Arguments[0]);
        });
    }

    [Fact]
    public async Task 端到端_ExecuteDelete_子查询_删除孤儿行()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-subq-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AbDbContext>()
                .UseSqlSugar($"Data Source={databasePath}")
                .Options;

            using (var setup = new AbDbContext(options))
            {
                setup.Database.EnsureCreated();
            }

            using (var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={databasePath}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true
            }))
            {
                client.Ado.ExecuteCommand("INSERT INTO ab_parents (Id, TenantId) VALUES (1, 1)");
                client.Ado.ExecuteCommand("INSERT INTO ab_children (Id, ParentId, TenantId) VALUES (1, 1, 1)");
                client.Ado.ExecuteCommand("INSERT INTO ab_children (Id, ParentId, TenantId) VALUES (2, 999, 1)");
            }

            await using var context = new AbDbContext(options);

            // 形状对齐 backend 真实代码：外层 + 内层都带 IgnoreQueryFilters
            var deleted = await context.Set<AbChild>()
                .IgnoreQueryFilters()
                .Where(child =>
                    child.TenantId == 1 &&
                    !context.Set<AbParent>()
                        .IgnoreQueryFilters()
                        .Any(parent => parent.Id == child.ParentId && parent.TenantId == child.TenantId))
                .ExecuteDeleteAsync();

            Assert.Equal(1, deleted);
            Assert.Equal(1, await context.Set<AbChild>().CountAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(databasePath); } catch { }
        }
    }

    private static void WithDatabase(Action<AbDbContext, SqlSugarClient> action)
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-shape-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AbDbContext>()
                .UseSqlSugar($"Data Source={databasePath}")
                .Options;

            using (var setup = new AbDbContext(options))
            {
                setup.Database.EnsureCreated();
            }

            using var context = new AbDbContext(options);
            var client = context.GetService<SqlSugarClientProvider>().Client;
            action(context, client);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(databasePath); } catch { }
        }
    }
}

[System.ComponentModel.DataAnnotations.Schema.Table("ab_parents")]
public class AbParent
{
    public int Id { get; set; }

    public int TenantId { get; set; }
}

[System.ComponentModel.DataAnnotations.Schema.Table("ab_children")]
public class AbChild
{
    public int Id { get; set; }

    public int ParentId { get; set; }

    public int TenantId { get; set; }
}

public class AbDbContext(DbContextOptions<AbDbContext> options) : DbContext(options)
{
    public DbSet<AbParent> Parents => Set<AbParent>();

    public DbSet<AbChild> Children => Set<AbChild>();
}
