using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 建表脚本的跨方言形状探针（免连库）：用假连接串驱动 SqlSugar 的 DDL 模板，
/// 断言索引与外键 ALTER 的标识符按各家 SqlBuilder 翻译。非连库实测，只验证 SQL 形状。
/// </summary>
public class SqlSugarGenerateScriptDialectProbeTests
{
    [Theory]
    [InlineData(DbType.PostgreSQL,
        "Host=localhost;Database=x;Username=x;Password=x",
        "\"ix_script_posts_blogid_title\"", "\"script_posts\"", "\"blogid\"", "\"title\"",
        "ALTER TABLE \"script_posts\" ADD CONSTRAINT \"fk_script_posts_script_blogs_blogid\" FOREIGN KEY (\"blogid\") REFERENCES \"script_blogs\" (\"id\")")]
    [InlineData(DbType.MySql,
        "Server=localhost;Database=x;Uid=x;Pwd=x",
        "`IX_script_posts_BlogId_Title`", "`script_posts`", "`BlogId`", "`Title`",
        "ALTER TABLE `script_posts` ADD CONSTRAINT `FK_script_posts_script_blogs_BlogId` FOREIGN KEY (`BlogId`) REFERENCES `script_blogs` (`Id`)")]
    [InlineData(DbType.SqlServer,
        "Server=localhost;Database=x;User Id=x;Password=x",
        "[IX_script_posts_BlogId_Title]", "[script_posts]", "[BlogId]", "[Title]",
        "ALTER TABLE [script_posts] ADD CONSTRAINT [FK_script_posts_script_blogs_BlogId] FOREIGN KEY ([BlogId]) REFERENCES [script_blogs] ([Id])")]
    public void 建表脚本_索引与外键标识符按方言翻译(DbType dbType, string connectionString,
        string indexName, string tableName, string blogId, string title, string foreignKeyAlter)
    {
        var options = new DbContextOptionsBuilder<ScriptDbContext>()
            .UseSqlSugar(connectionString, dbType)
            .Options;

        using var context = new ScriptDbContext(options);
        var script = context.Database.GenerateCreateScript();

        Assert.Contains($"CREATE UNIQUE INDEX {indexName} ON {tableName} ({blogId}, {title})", script, StringComparison.Ordinal);
        Assert.Contains(foreignKeyAlter, script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DbType.PostgreSQL, "Host=localhost;Database=x;Username=x;Password=x", "DEFAULT 100", "DEFAULT 'db-default'")]
    [InlineData(DbType.MySql, "Server=localhost;Database=x;Uid=x;Pwd=x", "DEFAULT 100", "DEFAULT ('db-default')")]
    public void 建表脚本_列默认值按方言输出(DbType dbType, string connectionString, string numericDefault, string stringDefault)
    {
        var options = new DbContextOptionsBuilder<DefaultValueDbContext>()
            .UseSqlSugar(connectionString, dbType)
            .Options;

        using var context = new DefaultValueDbContext(options);
        var script = context.Database.GenerateCreateScript();

        Assert.Contains(numericDefault, script, StringComparison.Ordinal);
        Assert.Contains(stringDefault, script, StringComparison.Ordinal);
    }
}
