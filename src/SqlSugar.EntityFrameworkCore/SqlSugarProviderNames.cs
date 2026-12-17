using SqlSugar;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 连接字符串 providers 前缀：<c>sqlsugar-&lt;dbtype&gt;:&lt;connectionString&gt;</c>。
/// <list type="bullet">
///   <item><c>sqlsugar-</c> 表示“使用 SqlSugar Provider”；</item>
///   <item>后缀是 SqlSugar <see cref="DbType" /> 的名字（如 <c>sqlsugar-sqlite</c>、<c>sqlsugar-mysql</c>、<c>sqlsugar-dm</c>、<c>sqlsugar-kdbndp</c>）；</item>
///   <item>冒号后为真实连接字符串。</item>
/// </list>
/// 后缀按 <see cref="DbType" /> 枚举名解析，SqlSugar 新增方言时本库无需改代码。
/// </summary>
public static class SqlSugarProviderNames
{
    /// <summary>Provider 前缀。</summary>
    public const string Prefix = "sqlsugar-";

    /// <summary>常见别名 → 数据库类型（<see cref="DbType" /> 枚举名本身也支持，不区分大小写）。</summary>
    private static readonly Dictionary<string, DbType> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["postgres"] = DbType.PostgreSQL,
        ["pgsql"] = DbType.PostgreSQL,
        ["npgsql"] = DbType.PostgreSQL,
        ["mssql"] = DbType.SqlServer,
        ["sqlserver"] = DbType.SqlServer,
        ["sqlite3"] = DbType.Sqlite,
    };

    /// <summary>该 provider 名是否属于 SqlSugar 前缀。</summary>
    public static bool Matches(string? providerName)
        => !string.IsNullOrWhiteSpace(providerName)
           && providerName.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>解析 <c>sqlsugar-&lt;dbtype&gt;</c> → <see cref="DbType" />。失败返回 false。</summary>
    public static bool TryParse(string? providerName, out DbType databaseType)
    {
        databaseType = default;
        if (!Matches(providerName))
        {
            return false;
        }

        var suffix = providerName!.Trim()[Prefix.Length..];
        if (suffix.Length == 0)
        {
            return false;
        }

        if (Aliases.TryGetValue(suffix, out var aliased))
        {
            databaseType = aliased;
            return true;
        }

        return Enum.TryParse(suffix, ignoreCase: true, out databaseType) && Enum.IsDefined(databaseType);
    }
}
