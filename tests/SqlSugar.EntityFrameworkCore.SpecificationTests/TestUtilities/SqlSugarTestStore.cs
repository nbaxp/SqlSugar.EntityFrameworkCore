using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.TestUtilities;

namespace SqlSugar.EntityFrameworkCore.SpecificationTests.TestUtilities;

/// <summary>
/// 官方 Specification Tests 的存储实现：每个 store 对应一个独立的 SQLite 文件，
/// 建表由 <c>EnsureCreated</c>（EF 模型 → SqlSugar CodeFirst）完成。
/// </summary>
public class SqlSugarTestStore(string name = null!, bool shared = true) : TestStore(name, shared)
{
    public static SqlSugarTestStore GetOrCreate(string name) => new(name);

    public static SqlSugarTestStore Create(string name) => new(name, shared: false);

    public override DbContextOptionsBuilder AddProviderOptions(DbContextOptionsBuilder builder)
        => builder.UseSqlSugar(GetConnectionString());

    /// <summary>SQLite 文件级隔离：先删表再按 EF 模型重建。</summary>
    public override async Task CleanAsync(DbContext context)
    {
        await context.Database.EnsureDeletedAsync();
        await context.Database.EnsureCreatedAsync();
    }

    private string GetConnectionString()
    {
        var directory = Path.Combine(Path.GetTempPath(), "wta-sugar-spec-tests");
        Directory.CreateDirectory(directory);
        return $"Data Source={Path.Combine(directory, $"{Sanitize(Name)}.db")}";
    }

    private static string Sanitize(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "default";
        }

        var chars = name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        return new string(chars);
    }
}
