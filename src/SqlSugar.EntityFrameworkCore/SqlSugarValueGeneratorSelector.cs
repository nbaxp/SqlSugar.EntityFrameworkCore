using System.Numerics;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.ValueGeneration;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// 值生成策略：
/// 1. **单列整型主键**（数据库自增列）→ 临时值生成器，插入后由 Provider 回填数据库生成的真实值；
/// 2. 其它“存储生成”的数值列（如复合主键中的生成列）→ SqlSugar/数据库无法生成，故由客户端产生真实值
///    （与 <c>RelationalValueGeneratorSelector</c> 的差别：它给临时值、等存储回填；我们的写入路径不回读任意生成列，因此直接给出真实值）；
/// 3. 其余交给基类（Guid / string / byte[] 等）。
/// 服务契约：<c>IValueGeneratorSelector</c> 是 Provider 必须注册的服务，否则 EF 会抛 “no value generator is available …”。
/// 参考口径以 <c>EFCore.Relational</c>（<c>RelationalValueGeneratorSelector</c>）/ <c>EFCore.Sqlite</c> 为准。
/// </summary>
internal sealed class SqlSugarValueGeneratorSelector : ValueGeneratorSelector
{
    private readonly TemporaryNumberValueGeneratorFactory _temporaryNumberFactory = new();

    public SqlSugarValueGeneratorSelector(ValueGeneratorSelectorDependencies dependencies)
        : base(dependencies)
    {
    }

    /// <inheritdoc />
    protected override ValueGenerator? FindForType(IProperty property, ITypeBase typeBase, Type clrType)
    {
        // 列有数据库默认值（HasDefaultValue / HasDefaultValueSql）：必须给**临时值**，
        // 让 EF 把该属性标成“由数据库生成”。否则下面的客户端递增生成器会塞进一个真实值，
        // 插入就写的是假值、数据库默认值永远用不上。
        if (property.ValueGenerated != ValueGenerated.Never && HasDatabaseDefault(property))
        {
            return IsNumeric(clrType)
                ? _temporaryNumberFactory.Create(property, typeBase)
                : (ValueGenerator)Activator.CreateInstance(typeof(TemporaryDefaultValueGenerator<>).MakeGenericType(clrType))!;
        }

        if (property.ValueGenerated != ValueGenerated.Never && IsNumeric(clrType))
        {
            return IsSingleColumnKey(property, typeBase)
                ? _temporaryNumberFactory.Create(property, typeBase)
                : CreateClientSideGenerator(clrType);
        }

        return base.FindForType(property, typeBase, clrType);
    }

    /// <summary>该列是否声明了数据库默认值（必须读注解：<c>GetDefaultValue()</c> 在无注解时返回 Sentinel）。</summary>
    private static bool HasDatabaseDefault(IProperty property)
        => property.FindAnnotation(RelationalAnnotationNames.DefaultValueSql) is not null
           || property.FindAnnotation(RelationalAnnotationNames.DefaultValue) is not null;

    private static bool IsSingleColumnKey(IProperty property, ITypeBase typeBase)
        => typeBase is IEntityType entityType
           && entityType.FindPrimaryKey() is { Properties.Count: 1 } primaryKey
           && primaryKey.Properties[0] == property;

    private static ValueGenerator? CreateClientSideGenerator(Type clrType)
        => IsNumeric(clrType)
            ? (ValueGenerator)Activator.CreateInstance(typeof(ClientSideSequenceValueGenerator<>).MakeGenericType(clrType))!
            : null;

    private static bool IsNumeric(Type clrType)
        => clrType == typeof(int) || clrType == typeof(long) || clrType == typeof(short) || clrType == typeof(byte)
           || clrType == typeof(sbyte) || clrType == typeof(uint) || clrType == typeof(ulong) || clrType == typeof(ushort)
           || clrType == typeof(decimal) || clrType == typeof(float) || clrType == typeof(double);

    /// <summary>
    /// 任意 CLR 类型的临时值生成器：值本身没有意义（真实值由数据库默认值产生），
    /// 只用于让 EF 把该属性标记为临时值，从而使写入路径省略该列、插入后回读真实值。
    /// </summary>
    private sealed class TemporaryDefaultValueGenerator<T> : ValueGenerator<T>
    {
        public override bool GeneratesTemporaryValues => true;

        public override T Next(EntityEntry entry) => default!;
    }

    /// <summary>客户端递增的数值生成器（非临时值）。</summary>
    private sealed class ClientSideSequenceValueGenerator<T> : ValueGenerator<T>
        where T : struct, INumber<T>
    {
        private T _current;

        public override bool GeneratesTemporaryValues => false;

        public override T Next(EntityEntry entry) => _current = _current + T.One;
    }
}
