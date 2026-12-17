using Microsoft.EntityFrameworkCore.Storage;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// SqlSugar Provider 的类型映射源：为标量类型提供最小映射，使 EF Core 模型可完成构建。
/// 列类型推导与类型转换由 SqlSugar 负责。
/// </summary>
internal sealed class SqlSugarTypeMappingSource : TypeMappingSource
{
    /// <summary>SqlSugar 可直接处理的标量类型。</summary>
    private static readonly HashSet<Type> SupportedTypes =
    [
        typeof(string), typeof(decimal), typeof(DateTime), typeof(DateTimeOffset),
        typeof(TimeSpan), typeof(Guid), typeof(byte[]), typeof(char)
    ];

    public SqlSugarTypeMappingSource(TypeMappingSourceDependencies dependencies)
        : base(dependencies)
    {
    }

    /// <inheritdoc />
    protected override CoreTypeMapping? FindMapping(in TypeMappingInfo mappingInfo)
    {
        var clrType = mappingInfo.ClrType;
        if (clrType is null)
        {
            return null;
        }

        var underlyingType = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (underlyingType.IsEnum || underlyingType.IsPrimitive || SupportedTypes.Contains(underlyingType))
        {
            return new SqlSugarTypeMapping(clrType);
        }

        return null;
    }
}
