using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 真连数据库的同一组用例：每个 DbType 独立建库、执行相同语义、结束时清库。
/// 默认只跑 SQLite；WTA_TEST_ALL_DB=1 扩展到 MySQL / PostgreSQL；WTA_TEST_DM=1 追加达梦；WTA_TEST_KINGBASE=1 追加人大金仓；WTA_TEST_OPENGAUSS=1 追加 openGauss；WTA_TEST_DORIS=1 追加 Doris；WTA_TEST_SQLSERVER=1 追加 SQL Server；WTA_TEST_ORACLE=1 追加 Oracle。
/// WTA_TEST_DBTYPE 指定单个 DbType 时只生成该库的用例，供串行脚本逐库执行；默认行为不变。
/// </summary>
public class SqlSugarMultiDatabaseTests
{
    public static TheoryData<DbType> Databases
    {
        get
        {
            var data = new TheoryData<DbType>();
            if (Environment.GetEnvironmentVariable("WTA_TEST_DBTYPE") is { Length: > 0 } single)
            {
                if (!Enum.TryParse(single, ignoreCase: true, out DbType dbType) || !Enum.IsDefined(dbType))
                {
                    throw new InvalidOperationException($"WTA_TEST_DBTYPE 不是有效的 DbType：{single}");
                }

                data.Add(dbType);
                return data;
            }

            data.Add(DbType.Sqlite);
            if (Environment.GetEnvironmentVariable("WTA_TEST_ALL_DB") == "1")
            {
                data.Add(DbType.MySql);
                data.Add(DbType.PostgreSQL);
            }

            if (Environment.GetEnvironmentVariable("WTA_TEST_DM") == "1")
            {
                data.Add(DbType.Dm);
            }

            if (Environment.GetEnvironmentVariable("WTA_TEST_KINGBASE") == "1")
            {
                data.Add(DbType.Kdbndp);
            }

            if (Environment.GetEnvironmentVariable("WTA_TEST_OPENGAUSS") == "1")
            {
                data.Add(DbType.OpenGauss);
            }

            if (Environment.GetEnvironmentVariable("WTA_TEST_DORIS") == "1")
            {
                data.Add(DbType.Doris);
            }

            if (Environment.GetEnvironmentVariable("WTA_TEST_SQLSERVER") == "1")
            {
                data.Add(DbType.SqlServer);
            }

            if (Environment.GetEnvironmentVariable("WTA_TEST_ORACLE") == "1")
            {
                data.Add(DbType.Oracle);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task 三方数据库_增删改查与值转换真实落库(DbType dbType)
    {
        await using var database = await MultiDatabaseTestDatabase.CreateAsync(dbType);

        if (dbType == DbType.Kdbndp)
        {
            Assert.Equal("oracle", (await database.ScalarAsync("show database_mode;"))?.Trim().ToLowerInvariant());
        }

        int id;
        await using (var context = new TaggedDbContext(database.TaggedOptions))
        {
            var record = new TaggedRecord { Tag = "alpha", Note = "n1" };
            context.Records.Add(record);
            Assert.Equal(1, await context.SaveChangesAsync());
            id = record.Id;
        }

        Assert.Equal("v:alpha", await database.ScalarAsync(Sql(dbType, $"SELECT Tag FROM tagged_records WHERE Id = {id}")));

        await using (var context = new TaggedDbContext(database.TaggedOptions))
        {
            var record = await context.Records.SingleAsync(item => item.Id == id);
            record.Tag = "beta";
            record.Note = "n2";
            Assert.Equal(1, await context.SaveChangesAsync());
        }

        Assert.Equal("v:beta", await database.ScalarAsync(Sql(dbType, $"SELECT Tag FROM tagged_records WHERE Id = {id}")));
        Assert.Equal("n2", await database.ScalarAsync(Sql(dbType, $"SELECT Note FROM tagged_records WHERE Id = {id}")));

        await using (var context = new TaggedDbContext(database.TaggedOptions))
        {
            var record = await context.Records.SingleAsync(item => item.Id == id);
            context.Records.Remove(record);
            Assert.Equal(1, await context.SaveChangesAsync());
        }

        Assert.Equal("0", await database.ScalarAsync(Sql(dbType, $"SELECT COUNT(*) FROM tagged_records WHERE Id = {id}")));
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task 三方数据库_事务回滚后数据不存在(DbType dbType)
    {
        await using var database = await MultiDatabaseTestDatabase.CreateAsync(dbType);

        await using (var context = new TaggedDbContext(database.TaggedOptions))
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Records.Add(new TaggedRecord { Tag = "gamma", Note = "n3" });
            Assert.Equal(1, await context.SaveChangesAsync());
            await transaction.RollbackAsync();
        }

        Assert.Equal("0", await database.ScalarAsync(Sql(dbType, "SELECT COUNT(*) FROM tagged_records")));
    }

    // 人大金仓 Oracle 模式下裸标识符按大写解析，而 EF 建表保留模型里的大小写 → 原始 SQL 需显式加引号。
    private static string Sql(DbType dbType, string sql)
        => dbType == DbType.Kdbndp
            ? sql.Replace("tagged_records", "\"tagged_records\"", StringComparison.Ordinal)
                 .Replace("Tag", "\"Tag\"", StringComparison.Ordinal)
                 .Replace("Note", "\"Note\"", StringComparison.Ordinal)
                 .Replace("Id", "\"Id\"", StringComparison.Ordinal)
            : sql;
}
