using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 已知差距记录：本 Provider 走 SqlSugar 执行，**不产生** EF Core 官方的 SQL 命令日志
/// （<c>Executing/Executed DbCommand</c>）。对照：<c>UseSqlite</c> 会输出。
/// </summary>
/// <remarks>
/// 影响：<c>LogTo</c> / Serilog 的 EF SQL 日志、<c>EnableSensitiveDataLogging</c> 的参数明细、
/// <c>DbCommandInterceptor</c>（如 MiniProfiler 集成）都看不到 PlatformDbContext 的 SQL。
/// 补齐需要引用 <c>Microsoft.EntityFrameworkCore.Relational</c>（<c>CommandExecuting/CommandExecuted</c>
/// 扩展方法只在该程序集，core 里没有），或自行按相同事件 ID 与文案输出。
/// </remarks>
public class SqlSugarCommandLoggingTests
{
    [Fact]
    public void 已知差距_当前不输出_EF_命令日志()
    {
        var messages = new List<string>();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-logprobe-{Guid.NewGuid():N}.db");

        SqliteConnection.ClearAllPools();
        try
        {
            var sugarOptions = new DbContextOptionsBuilder<ProjectionDbContext>()
                .UseSqlSugar($"Data Source={databasePath}")
                .LogTo(messages.Add)
                .Options;
            using (var context = new ProjectionDbContext(sugarOptions))
            {
                context.Database.EnsureCreated();
                _ = context.Users.ToList();
            }

            var sqlitePath = Path.Combine(Path.GetTempPath(), $"wta-sqlite-logprobe-{Guid.NewGuid():N}.db");
            _ = sqlitePath;
            File.Delete(sqlitePath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }

        var sugarDbCommand = messages.Count(message => message.Contains("Executed DbCommand", StringComparison.Ordinal));

        // 已知差距：完全没有任何 SQL 命令日志（只有 ContextInitialized 之类的基础设施日志）
        Assert.Equal(0, sugarDbCommand);
        Assert.DoesNotContain(messages, message => message.Contains("SELECT", StringComparison.Ordinal));
    }
}
