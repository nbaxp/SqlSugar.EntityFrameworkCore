using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

using DataColumn = System.Data.DataColumn;
using DataTable = System.Data.DataTable;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>inbox 状态（与 backend 的 InboxStatus 同形）。</summary>
public enum InboxState
{
    Received = 0,
    Processing = 1,
    Processed = 2,
    Failed = 3
}

/// <summary>ExecuteUpdate 测试实体（对应 backend 的 InboxEvent）。</summary>
[System.ComponentModel.DataAnnotations.Schema.Table("upd_inbox")]
public class InboxRecord
{
    public Guid Id { get; set; }

    public Guid MessageId { get; set; }

    public InboxState Status { get; set; }

    public string? Error { get; set; }

    public int RetryCount { get; set; }

    public string? LockedBy { get; set; }

    public DateTime? LockedUntil { get; set; }

    public DateTime? ProcessingTime { get; set; }

    public DateTime? ProcessedTime { get; set; }
}

public class UpdateDbContext(DbContextOptions<UpdateDbContext> options) : DbContext(options)
{
    public DbSet<InboxRecord> Inbox => Set<InboxRecord>();
}

/// <summary>查询级批量更新（ExecuteUpdate / SetProperty 链）验证——backend 的 inbox 领取/标记场景。</summary>
public class SqlSugarExecuteUpdateTests
{
    private static readonly Guid MessageA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid MessageB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid MessageC = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public async Task ExecuteUpdate_常量_捕获变量_列自增_空值()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var error = "boom";
            var workerId = "worker-1";
            var now = new DateTime(2026, 10, 8, 12, 0, 0, DateTimeKind.Utc);

            await using var context = new UpdateDbContext(options);

            var affected = await context.Inbox
                .Where(item => item.MessageId == MessageA)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, InboxState.Failed)
                    .SetProperty(item => item.Error, error)
                    .SetProperty(item => item.RetryCount, item => item.RetryCount + 1)
                    .SetProperty(item => item.LockedBy, workerId)
                    .SetProperty(item => item.LockedUntil, (DateTime?)null)
                    .SetProperty(item => item.ProcessingTime, now));

            Assert.Equal(1, affected);

            var row = QueryRow(databasePath, MessageA);
            Assert.Equal(3, row["Status"]);
            Assert.Equal("boom", row["Error"]);
            Assert.Equal(1, row["RetryCount"]);
            Assert.Equal("worker-1", row["LockedBy"]);
            Assert.Null(row["LockedUntil"]);
            Assert.Equal(now, row["ProcessingTime"]);

            // 其它行不受影响
            Assert.Equal(0, (int)QueryRow(databasePath, MessageB)["RetryCount"]!);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task ExecuteUpdate_静态成员与表达式值()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            await using var context = new UpdateDbContext(options);

            var before = DateTime.UtcNow;

            var affected = await context.Inbox
                .Where(item => item.MessageId == MessageB)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, InboxState.Processed)
                    .SetProperty(item => item.ProcessedTime, DateTime.UtcNow)
                    .SetProperty(item => item.RetryCount, item => item.RetryCount + 5));

            Assert.Equal(1, affected);

            var row = QueryRow(databasePath, MessageB);
            Assert.Equal(2, row["Status"]);
            Assert.Equal(5, row["RetryCount"]);
            Assert.True((DateTime)row["ProcessedTime"]! >= before.AddSeconds(-5));
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public async Task ExecuteUpdate_条件更新_原子领取语义()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            var workerId = "worker-2";
            var now = new DateTime(2026, 10, 8, 12, 30, 0, DateTimeKind.Utc);
            var lease = TimeSpan.FromMinutes(5);

            await using var context = new UpdateDbContext(options);

            // 与 backend TryClaimAsync 同形：条件 Where + 多列赋值，返回受影响行数
            var claimed = await context.Inbox
                .Where(item => item.MessageId == MessageC
                    && item.Status != InboxState.Processed
                    && (item.Status != InboxState.Processing || item.LockedUntil < now))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, InboxState.Processing)
                    .SetProperty(item => item.LockedBy, workerId)
                    .SetProperty(item => item.LockedUntil, now.Add(lease))
                    .SetProperty(item => item.ProcessingTime, now));

            Assert.Equal(1, claimed);

            var row = QueryRow(databasePath, MessageC);
            Assert.Equal(1, row["Status"]);
            Assert.Equal("worker-2", row["LockedBy"]);
            Assert.Equal(now.Add(lease), row["LockedUntil"]);

            // 已被领取（Processing 且未过期）→ 再次领取失败
            var again = await context.Inbox
                .Where(item => item.MessageId == MessageC
                    && item.Status != InboxState.Processed
                    && (item.Status != InboxState.Processing || item.LockedUntil < now))
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, InboxState.Processing));

            Assert.Equal(0, again);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    [Fact]
    public void ExecuteUpdate_同步版本()
    {
        var (databasePath, options) = CreateDatabase();
        try
        {
            using var context = new UpdateDbContext(options);

            var affected = context.Inbox
                .Where(item => item.MessageId == MessageA)
                .ExecuteUpdate(setters => setters.SetProperty(item => item.RetryCount, 42));

            Assert.Equal(1, affected);
            Assert.Equal(42, (int)QueryRow(databasePath, MessageA)["RetryCount"]!);
        }
        finally
        {
            DeleteDatabase(databasePath);
        }
    }

    private static (string DatabasePath, DbContextOptions<UpdateDbContext> Options) CreateDatabase()
    {
        SqliteConnection.ClearAllPools();
        var databasePath = Path.Combine(Path.GetTempPath(), $"wta-sugar-update-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<UpdateDbContext>()
            .UseSqlSugar($"Data Source={databasePath}")
            .Options;

        using (var context = new UpdateDbContext(options))
        {
            context.Database.EnsureCreated();
        }

        Seed(databasePath, MessageA, InboxState.Received, 0);
        Seed(databasePath, MessageB, InboxState.Received, 0);
        Seed(databasePath, MessageC, InboxState.Received, 0);

        return (databasePath, options);
    }

    private static void Seed(string databasePath, Guid messageId, InboxState status, int retryCount)
    {
        using var client = CreateClient(databasePath);
        client.Ado.ExecuteCommand(
            "INSERT INTO upd_inbox (Id, MessageId, Status, Error, RetryCount, LockedBy, LockedUntil, ProcessingTime, ProcessedTime) "
            + "VALUES (@id, @messageId, @status, NULL, @retryCount, NULL, NULL, NULL, NULL)",
            new SugarParameter("@id", Guid.NewGuid().ToString()),
            new SugarParameter("@messageId", messageId.ToString()),
            new SugarParameter("@status", (int)status),
            new SugarParameter("@retryCount", retryCount));
    }

    private static Dictionary<string, object?> QueryRow(string databasePath, Guid messageId)
    {
        using var client = CreateClient(databasePath);
        var table = client.Ado.GetDataTable(
            "SELECT Status, Error, RetryCount, LockedBy, LockedUntil, ProcessingTime, ProcessedTime FROM upd_inbox WHERE MessageId = @messageId",
            new SugarParameter("@messageId", messageId.ToString()));

        Assert.Single(table.Rows);
        var dataRow = table.Rows[0];
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (DataColumn column in table.Columns)
        {
            var value = dataRow[column];
            values[column.ColumnName] = value == DBNull.Value ? null : Normalize(value);
        }

        return values;
    }

    private static object? Normalize(object value)
    {
        if (value is long number)
        {
            if (number is >= int.MinValue and <= int.MaxValue)
            {
                return (int)number;
            }

            return number;
        }

        if (value is string text
            && DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        return value;
    }

    private static SqlSugarClient CreateClient(string databasePath) => new(new ConnectionConfig
    {
        ConnectionString = $"Data Source={databasePath}",
        DbType = DbType.Sqlite,
        IsAutoCloseConnection = true
    });

    private static void DeleteDatabase(string databasePath)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
    }
}
