using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SqlSugar.EntityFrameworkCore;

/// <summary>
/// SqlSugar Provider 的日志定义。当前不包含 Provider 专有事件，仅满足 EF Core 服务契约。
/// </summary>
internal sealed class SqlSugarLoggingDefinitions : LoggingDefinitions
{
}
