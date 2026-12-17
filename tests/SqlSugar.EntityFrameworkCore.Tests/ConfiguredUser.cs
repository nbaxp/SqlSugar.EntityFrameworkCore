namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>通过 Fluent API 声明映射的实体。</summary>
public class ConfiguredUser
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;
}
