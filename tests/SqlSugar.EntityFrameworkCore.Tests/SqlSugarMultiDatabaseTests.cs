using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

/// <summary>
/// 真连数据库的同一组用例：每个 DbType 独立建库、执行相同语义、结束时清库。
/// 默认只跑 SQLite；WTA_TEST_ALL_DB=1 扩展到 MySQL / PostgreSQL；WTA_TEST_DM=1 再追加达梦。
/// </summary>
public class SqlSugarMultiDatabaseTests
{
    public static TheoryData<DbType> Databases
    {
        get
        {
            var data = new TheoryData<DbType>();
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

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public async Task 三方数据库_增删改查与值转换真实落库(DbType dbType)
    {
        await using var database = await MultiDatabaseTestDatabase.CreateAsync(dbType);

        int id;
        await using (var context = new TaggedDbContext(database.TaggedOptions))
        {
            var record = new TaggedRecord { Tag = "alpha", Note = "n1" };
            context.Records.Add(record);
            Assert.Equal(1, await context.SaveChangesAsync());
            id = record.Id;
        }

        Assert.Equal("v:alpha", await database.ScalarAsync($"SELECT Tag FROM tagged_records WHERE Id = {id}"));

        await using (var context = new TaggedDbContext(database.TaggedOptions))
        {
            var record = await context.Records.SingleAsync(item => item.Id == id);
            record.Tag = "beta";
            record.Note = "n2";
            Assert.Equal(1, await context.SaveChangesAsync());
        }

        Assert.Equal("v:beta", await database.ScalarAsync($"SELECT Tag FROM tagged_records WHERE Id = {id}"));
        Assert.Equal("n2", await database.ScalarAsync($"SELECT Note FROM tagged_records WHERE Id = {id}"));

        await using (var context = new TaggedDbContext(database.TaggedOptions))
        {
            var record = await context.Records.SingleAsync(item => item.Id == id);
            context.Records.Remove(record);
            Assert.Equal(1, await context.SaveChangesAsync());
        }

        Assert.Equal("0", await database.ScalarAsync($"SELECT COUNT(*) FROM tagged_records WHERE Id = {id}"));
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

        Assert.Equal("0", await database.ScalarAsync("SELECT COUNT(*) FROM tagged_records"));
    }
}
