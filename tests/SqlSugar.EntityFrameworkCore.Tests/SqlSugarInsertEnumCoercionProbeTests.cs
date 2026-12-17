using Microsoft.Data.Sqlite;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 写入侧“枚举被强转成数字”的机制特征化：为什么插入要“先写原值再补 UPDATE”，以及真正的开关。
/// </summary>
/// <remarks>
/// 实测（AOP 捕获的绑定参数）：
/// 1. 默认实体插入：枚举 → <c>Convert.ToInt64</c>（参数为 Int64），所以要事后补 UPDATE 写字符串。
/// 2. 实体插入 + <c>MoreSettings.TableEnumIsString=true</c>：枚举 → <c>ToString()</c>（参数为 String）——这才是“一步写入”的开关。
/// 3. 字典插入（<c>Insertable&lt;T&gt;(Dictionary)</c>）：内部 <c>DeserializeObject&lt;T&gt;</c> 反序列化成实体后再走普通实体插入，
///    **照样强转**——所以“字典插入能绕过强转”的说法是错的（实测参数仍为 Int64）。
/// </remarks>
public class SqlSugarInsertEnumCoercionProbeTests
{
    [Fact]
    public void 实体插入_默认_枚举参数为整型()
    {
        var parameters = InsertAndCapture(tableEnumIsString: false, insert: static (client) =>
            client.Insertable(new OneOpRow { Title = "X", Status = OrderStatus.Paid, Amount = 2.5m, CreatedAt = DateTime.UtcNow }).ExecuteCommand());

        Assert.Equal("1", Value(parameters, "@Status"));
    }

    [Fact]
    public void 实体插入_TableEnumIsString_枚举参数为字符串()
    {
        var parameters = InsertAndCapture(tableEnumIsString: true, insert: static (client) =>
            client.Insertable(new OneOpRow { Title = "X", Status = OrderStatus.Paid, Amount = 2.5m, CreatedAt = DateTime.UtcNow }).ExecuteCommand());

        Assert.Equal("Paid", Value(parameters, "@Status"));
    }

    [Fact]
    public void 字典插入_仍被强转为整型()
    {
        var parameters = InsertAndCapture(tableEnumIsString: false, insert: static (client) =>
            client.Insertable<OneOpRow>(new Dictionary<string, object>
            {
                ["Id"] = 1,
                ["Title"] = "X",
                ["Status"] = "Paid",
                ["Amount"] = 2.5m,
                ["CreatedAt"] = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            }).ExecuteCommand());

        // 反序列化成实体后照常强转：字符串 "Paid" 也被写成整型 1。
        Assert.Equal("1", Value(parameters, "@Status"));
    }

    private static List<SugarParameter> InsertAndCapture(bool tableEnumIsString, Action<SqlSugarClient> insert)
    {
        SqliteConnection.ClearAllPools();
        var path = Path.Combine(Path.GetTempPath(), $"wta-onep-{Guid.NewGuid():N}.db");
        try
        {
            using var client = new SqlSugarClient(new ConnectionConfig
            {
                ConnectionString = $"Data Source={path}",
                DbType = DbType.Sqlite,
                IsAutoCloseConnection = true,
                MoreSettings = new ConnMoreSettings { TableEnumIsString = tableEnumIsString }
            });

            List<SugarParameter>? captured = null;
            client.Aop.OnLogExecuting = (sql, parameters) =>
            {
                if (sql.Contains("INSERT", StringComparison.OrdinalIgnoreCase))
                {
                    captured = parameters?.ToList();
                }
            };

            client.CodeFirst.InitTables<OneOpRow>();
            insert(client);
            return captured ?? [];
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static string? Value(List<SugarParameter> parameters, string name)
        => parameters.FirstOrDefault(parameter => parameter.ParameterName == name)?.Value?.ToString();
}
