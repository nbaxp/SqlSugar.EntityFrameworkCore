using System.ComponentModel.DataAnnotations.Schema;
using System.Text.RegularExpressions;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

using SqlSugar;

using Xunit;

namespace SqlSugar.EntityFrameworkCore.Tests;

[Table("proto_parent")]
public class ProtoParent
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Bio { get; set; }

    [NotMapped]
    public string? Ignored { get; set; }
}

[Table("proto_child")]
public class ProtoChild
{
    public int Id { get; set; }

    public int ParentId { get; set; }

    public ProtoParent? Parent { get; set; }
}

[Table("proto_composite")]
public class ProtoComposite
{
    public int A { get; set; }

    public int B { get; set; }
}

[Table("proto_keyless")]
public class ProtoKeyless
{
    public string? Data { get; set; }
}

public class ProtoDbContext(DbContextOptions<ProtoDbContext> options) : DbContext(options)
{
    public DbSet<ProtoParent> Parents => Set<ProtoParent>();

    public DbSet<ProtoChild> Children => Set<ProtoChild>();

    public DbSet<ProtoComposite> Composites => Set<ProtoComposite>();

    public DbSet<ProtoKeyless> Keyless => Set<ProtoKeyless>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<ProtoParent>(b =>
        {
            b.Property(x => x.Name).HasMaxLength(64).IsRequired();
            b.Property(x => x.Bio).HasMaxLength(128);
        });
        modelBuilder.Entity<ProtoChild>(b => b.HasOne(x => x.Parent).WithMany().HasForeignKey(x => x.ParentId));
        modelBuilder.Entity<ProtoComposite>(b => b.HasKey(x => new { x.A, x.B }));
        modelBuilder.Entity<ProtoKeyless>(b => b.HasNoKey());
    }
}

/// <summary>
/// 【原型/只验证】复刻 SqlSugar 的建表链（过滤 <c>IsIgnore</c> + 主键优先 + <c>$PrimaryKey</c> 替换），
/// 与 <c>InitTables</c> 实际执行产出的 DDL 做**语义对照**（忽略空白/换行/IF NOT EXISTS）。
/// 结果写入 <c>%TEMP%/wta-proto.out</c>。不修改生产代码。
/// </summary>
public class SqlSugarCreateReplicationPrototypeTests
{
    private static readonly System.Reflection.MethodInfo? EntityColumnToDbColumn =
        typeof(CodeFirstProvider).GetMethod("EntityColumnToDbColumn", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

    private static readonly System.Reflection.MethodInfo? GetCreateTableSql =
        typeof(DbMaintenanceProvider).GetMethod("GetCreateTableSql", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

    [Fact]
    public void 复刻建表SQL_与InitTables实际DDL语义对照()
    {
        var outPath = Path.Combine(Path.GetTempPath(), "wta-proto.out");
        var log = new System.Text.StringBuilder();

        SqliteConnection.ClearAllPools();
        var path = Path.Combine(Path.GetTempPath(), $"wta-proto-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<ProtoDbContext>().UseSqlSugar($"Data Source={path}").Options;
        try
        {
            Assert.NotNull(EntityColumnToDbColumn);
            Assert.NotNull(GetCreateTableSql);

            using (var context = new ProtoDbContext(options))
            {
                context.Database.EnsureCreated();
            }

            using var client = BuildMappedClient(options, path);
            var codeFirst = (CodeFirstProvider)client.CodeFirst;
            var dbMaintenance = (DbMaintenanceProvider)client.DbMaintenance;

            var results = new Dictionary<string, (string Replicated, string Actual)>();

            foreach (var clr in new[] { typeof(ProtoParent), typeof(ProtoChild), typeof(ProtoComposite), typeof(ProtoKeyless) })
            {
                var entityInfo = client.EntityMaintenance.GetEntityInfo(clr);
                var tableName = client.EntityMaintenance.GetTableName(clr);

                // 复刻：过滤 IsIgnore==false + 主键优先 + 列映射
                var columns = entityInfo.Columns
                    .Where(c => !c.IsIgnore)
                    .OrderBy(c => c.IsPrimarykey ? 0 : 1)
                    .Select(c => (DbColumnInfo)EntityColumnToDbColumn!.Invoke(codeFirst, [entityInfo, tableName, c])!)
                    .ToList();

                var sql = (string)GetCreateTableSql!.Invoke(dbMaintenance, [tableName, columns])!;

                // SQLite 的 $PrimaryKey 规则：>1 主键才拼 Primary key(...)，且要先剥掉列内联的 PRIMARY KEY
                string? primaryKeyInfo = null;
                if (columns.Count(c => c.IsPrimarykey) > 1)
                {
                    sql = sql.Replace("PRIMARY KEY AUTOINCREMENT", "").Replace("PRIMARY KEY", "");
                    primaryKeyInfo = string.Format(",\r\n Primary key({0})", string.Join(",", columns.Where(c => c.IsPrimarykey).Select(c => dbMaintenance.SqlBuilder.GetTranslationColumnName(c.DbColumnName)))).Replace("`", "\"");
                }
                sql = sql.Replace("$PrimaryKey", primaryKeyInfo);

                var actual = client.Ado.GetString($"SELECT sql FROM sqlite_master WHERE type='table' AND name='{tableName}'") ?? "<null>";

                log.AppendLine($"===== {clr.Name} ({tableName}) =====");
                log.AppendLine("[cols] " + string.Join(", ", entityInfo.Columns.Select(c => $"{c.DbColumnName}(pk={c.IsPrimarykey},id={c.IsIdentity},len={c.Length},null={c.IsNullable},type={c.DataType})")));
                log.AppendLine("[replicated] " + Normalize(sql));
                log.AppendLine("[actual]     " + Normalize(actual));
                log.AppendLine("[semantic-equal] " + (Normalize(sql) == Normalize(actual)));
                log.AppendLine();
                results[tableName] = (Normalize(sql), Normalize(actual));
            }

            // 特征化断言：复刻 DDL 与 InitTables 实际 DDL 语义一致（无 FK 的实体应逐字符一致）。
            Assert.Equal(results["proto_parent"].Actual, results["proto_parent"].Replicated);
            Assert.Equal(results["proto_composite"].Actual, results["proto_composite"].Replicated);
            Assert.Equal(results["proto_keyless"].Actual, results["proto_keyless"].Replicated);
            // 有 FK 的实体：复刻不含 FK；实际 = 复刻 + FK 子句
            Assert.DoesNotContain("FOREIGN KEY", results["proto_child"].Replicated);
            Assert.Contains("FOREIGN KEY", results["proto_child"].Actual);
            Assert.Contains(results["proto_child"].Replicated.TrimEnd(')', ' ').Trim(), results["proto_child"].Actual);

            log.AppendLine("===== 实际所有表 =====");
            foreach (var t in client.Ado.SqlQuery<string>("SELECT name || ' :: ' || COALESCE(sql,'') FROM sqlite_master WHERE type='table'"))
            {
                log.AppendLine(t);
            }
        }
        finally
        {
            File.WriteAllText(outPath, log.ToString());
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }

        Assert.True(true);
    }

    private static SqlSugarClient BuildMappedClient(DbContextOptions<ProtoDbContext> options, string path)
    {
        Microsoft.EntityFrameworkCore.Metadata.IModel model;
        using (var context = new ProtoDbContext(options))
        {
            model = context.Model;
        }

        var externalServices = new ConfigureExternalServices();
        SqlSugarModelMapping.Create(model).Apply(externalServices);
        return new SqlSugarClient(new ConnectionConfig
        {
            ConnectionString = $"Data Source={path}",
            DbType = DbType.Sqlite,
            IsAutoCloseConnection = true,
            ConfigureExternalServices = externalServices,
        });
    }

    private static string Normalize(string sql) => Regex.Replace(
        Regex.Replace(sql, "IF NOT EXISTS", " ", RegexOptions.IgnoreCase).Replace(";", " ").Trim(),
        "\\s+", " ");
}
