using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>【临时探针】对比 SqlSugar 各家 SqlBuilder 的标识符翻译（免连库），验证 PG 小写假设。</summary>
public class SqlBuilderNameProbeTests
{
    [Fact]
    public void 探针_各家标识符翻译()
    {
        var conns = new Dictionary<DbType, string>
        {
            [DbType.Sqlite] = "DataSource=x",
            [DbType.MySql] = "Server=localhost;Database=x;Uid=x;Pwd=x",
            [DbType.PostgreSQL] = "Host=localhost;Port=5432;Username=x;Password=x;Database=x",
            [DbType.SqlServer] = "Server=localhost;Database=x;User Id=x;Password=x",
        };
        var lines = new List<string>();
        foreach (var dbType in conns.Keys)
        {
            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = conns[dbType],
                DbType = dbType,
                IsAutoCloseConnection = true,
            });
            var sb = ((DbMaintenanceProvider)client.DbMaintenance).SqlBuilder;
            lines.Add($"{dbType}: table={sb.GetTranslationTableName("ChatMessage")} | col={sb.GetTranslationColumnName("CustomDomain")}");
        }

        File.WriteAllText(Path.Combine(Path.GetTempPath(), "sbname.out"), string.Join("\n", lines));
        Assert.Equal(4, lines.Count);
        // 特征化（版本耦合）：钉住 SqlSugar 各家标识符翻译（我们的 DDL 依赖它们与建表一致）。
        Assert.Equal("Sqlite: table=`ChatMessage` | col=`CustomDomain`", lines[0]);
        Assert.Equal("MySql: table=`ChatMessage` | col=`CustomDomain`", lines[1]);
        Assert.Equal("PostgreSQL: table=\"chatmessage\" | col=\"customdomain\"", lines[2]);
        Assert.Equal("SqlServer: table=[ChatMessage] | col=[CustomDomain]", lines[3]);
    }
}
