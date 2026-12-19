# SqlSugar EF Core Provider（`SqlSugar.EntityFrameworkCore`）

## 项目概览

**目标**：做一个完善的 EF Core Provider，让 EF Core 能访问 SqlSugar 支持、但 EF Core 缺少成熟 provider 的数据库。

**当前实现**：精简版——替换 EF 内部 `IQueryCompiler` 接管查询与 `SaveChanges`，未实现完整 EF 关系型 Provider 契约；查询形状按《能力与限制矩阵》部分下推为 SQL、部分回退客户端求值、部分明确报错。

**不建议**：EF Core 已有成熟 provider 的数据库（SQLite、SQL Server、PostgreSQL 等），不建议使用本库。

包名 / 命名空间 / 程序集名均为 `SqlSugar.EntityFrameworkCore`（`net10.0`）。

- 库：`src/SqlSugar.EntityFrameworkCore`
- 测试：`tests/SqlSugar.EntityFrameworkCore.Tests`（xunit v3 + Microsoft.Testing.Platform）
- 官方规格测试：`tests/SqlSugar.EntityFrameworkCore.SpecificationTests`（xunit v2 + `YTest.MTP.XUnit2`）

包版本由根 `Directory.Packages.props` 中央管理；测试运行器由根 `global.json` 固定为 MTP，统一在**仓库根**执行 `dotnet test`（测试工程目录内不放 `global.json`，裸跑会落到 VSTest 并报 MTP 冲突）。

可选国产库驱动由调用方单独安装：`SqlSugarCore.Dm`（达梦）、`SqlSugarCore.Kdbndp`（人大金仓）；本包不把它们作为运行时依赖。连接串 provider 名为 `sqlsugar-dm`、`sqlsugar-kdbndp`。openGauss 走 Npgsql 方式（`DbType.OpenGauss`），无需额外包，但连接串需附加 `No Reset On Close=true`。Doris（`DbType.Doris`）走 MySQL 协议，SqlSugar 内部复用 `MySqlProvider`，无需额外国产驱动；连接串按 MySQL 客户端写法（默认端口 `9030`）。

## 快速开始

```csharp
services.AddDbContext<AppDbContext>(options =>
    options.UseSqlSugar("Server=localhost;Database=app;Uid=root;Pwd=***", DbType.MySql));
```

`UseSqlSugar` 四个重载：`(string connectionString, DbType dbType = DbType.Sqlite, bool isAutoCloseConnection = true)` 及强类型 `DbContextOptionsBuilder<TContext>` 版本；`(DbConnection connection, DbType dbType = DbType.Sqlite)` 及强类型版本（**外部连接**由调用方持有，Provider 不自动关闭，可与 ADO.NET 共用连接/事务）。数据库类型直接用 SqlSugar 的 `DbType`，新增方言无需改本库代码或发版。选库遵循上节“不建议”规则。

建表统一走 `Database.EnsureCreated()`；**不提供 EF Migrations**（产品范围决策）。

可运行示例见 `samples/SqlSugar.EntityFrameworkCore.Sample`（默认 SQLite 临时文件，`SAMPLE_DBTYPE` / `SAMPLE_CONNECTION` 可切库）。示例按宿主形态搭建：Guid 主键、枚举存字符串、`DateTime`→UTC、具名全局过滤器、乐观锁、自引用树、唯一索引、审计拦截器、显式事务、`ExecuteSqlRaw` 与 `ExecuteDelete`。

> **开发约定（强制；细则见 `AGENTS.md`）**
>
> 1. 每新增/修改一个能力，必须同时落地对应测试；正向断言结果，反向/闸门断言降级或明确报错。
> 2. 下推类改动必须有可判别断言：SQL 形状或变更跟踪，不能只断言结果。
> 3. 新增能力必须在本文《能力 ↔ 测试对照表》登记；按能力名 grep 不算覆盖证据。
> 4. 改动后执行 `dotnet format`、build、仓库根 `dotnet test` 和 sample；提交前跑全量矩阵（默认 SQLite 331 / 全量 335）。
> 5. 包版本统一登记在 `Directory.Packages.props`，不随手在 csproj 写版本号。
> 6. 数据库特定代码只允许出现在 `SqlSugarDialect`；用 `grep DbType.`、方言 SQL（`sqlite_master` / `PRAGMA` / 引号字面量）确认没有漏出方言文件。
> 7. 第 6 条例外：provider 名解析、`DatabaseType` 配置字段、对外枚举映射。

> **文档范围**：本文只描述当前实现（实现边界 / 能力矩阵 / 已知限制 / 待办）。接入点替换 `IQueryCompiler`（EF 内部 API，需抑制 `EF1001`，不承诺跨版本兼容），SQL 生成与结果物化交给 SqlSugar；早期《原始规划》已移除。

## 主要参考资料

- EF Core Provider 开发：https://learn.microsoft.com/en-us/ef/core/providers/writing-a-provider
- EF Core / Relational / Sqlite / SqlServer：https://github.com/dotnet/efcore
- Npgsql Provider：https://github.com/npgsql/efcore.pg
- EF Core Specification Tests：https://github.com/dotnet/efcore/tree/main/test/EFCore.Relational.Specification.Tests
- SqlSugar 源码：https://github.com/DotNetNext/SqlSugar

---

## 实现设计（精简）

- **接入点**：替换 `IQueryCompiler`；该 DbContext 中由 EF `EntityQueryProvider` 执行的 LINQ 查询在进入 EF 翻译/编译管线前被接管，业务代码无需改动。
- **服务注册**：补齐 `IDatabaseProvider`、`LoggingDefinitions`、`IDatabase`、`IDatabaseCreator`、`IDbContextTransactionManager`、`ITypeMappingSource`（Singleton）、`IValueGeneratorSelector`、`SqlSugarClientProvider`、两个抛异常的占位工厂，以及关系型 Facade 补丁 `IRelationalConnection` / `IRelationalDatabaseCreator` / `IRawSqlCommandBuilder` / `IRelationalCommandDiagnosticsLogger` / `IDatabaseFacadeDependencies`。未注册 `EFCore.Relational` 那套查询/迁移服务；行为口径仍以 `EFCore.Sqlite` / `EFCore.Relational` 为准，InMemory 不作基准。
- **查询执行**：解析表达式树 → 元素类型 + 有序运算符 + 终止运算符 → 反射映射到 `ISugarQueryable<T>`；闭包折叠由 `SqlSugarExpressionEvaluator` 完成，SQL 生成与执行完全交给 SqlSugar。
- **模型映射**：读取 EF 的 `Relational:TableName` / `Relational:ColumnName` 注解及 `[Table]` / `[Column]`，经 SqlSugar `EntityNameService` / `EntityService` 注入；`ToTable` / `HasColumnName` 与特性均生效。精度取 `Precision` / `Scale` 映射为 `decimal(p,s)`。表名前缀按 DbContext 类型设置 `ConfigId`，同一实体跨上下文可映射不同前缀表。
- **建表**：`EnsureCreated()` 基于 EF 模型调用 SqlSugar CodeFirst；索引由 `DbMaintenance.CreateIndex` 显式创建；外键约束由 Provider 按 EF 模型补齐（SQLite 对空表用原 DDL 重建并开启 `foreign_keys`）；列默认值在列定义处内联 `DEFAULT`，未赋值列插入时省略并按主键回读。
- **写入**：Added → `Insertable`（自增回填）；Modified → 只写被修改列；Deleted → `Deleteable`；WHERE 由主键 + 并发令牌原值构成，0 行受影响抛 `DbUpdateConcurrencyException`。多命令按预计数自动包事务。
- **跟踪**：查询结果默认进 EF `ChangeTracker`（含标识解析），`AsNoTracking` 等标记跳过；Include 子实体按 `Unchanged` 跟踪后挂载。
- **值转换**：读侧物化后回转换；枚举全量映射为字符串时由 SqlSugar `TableEnumIsString` 一步写入，其余转换插入后仅在值变化时补一条 `UPDATE`，更新时拆为普通列 `UPDATE` + 转换列 `SetColumns`；查询参数由 `SqlSugarValueConversionRewriter` 改写为 provider 值。
- **JOIN / 分组 / 投影边界**：支持 `SelectMany`、多跳集合/引用导航、集合内再投影下推为 `INNER JOIN`；支持形状的 `Join` 下推为 `INNER JOIN`；`join…into…DefaultIfEmpty()` 下推为 `LEFT JOIN`；`GroupJoin` 分组只被聚合消费时下推为相关标量子查询；`GroupBy` 聚合投影下推为 `GROUP BY`，`GroupBy(...).Where` 下推为 `HAVING`。投影后可翻译子集的过滤/排序由 `SqlSugarProjectionCommuter` 安全交换后下推。回退与报错边界见《已知限制》第 2、3 条。
- **导航与过滤器**：Include/ThenInclude 与字符串路径按批查 + 外键分组挂载；全局过滤器按实体声明隐式拼入，`IgnoreQueryFilters()` 全关、具名只关同名；`ContextRebindingVisitor` 把捕获的 DbContext 重绑到当前实例。
- **其他契约**：`ExecuteSqlRaw*` 交给 SqlSugar `Ado`；`FromSql*` 物化源后客户端求值；`Reverse` 翻转已有排序，无排序时明确报错；外部连接/共享事务由调用方持有；关系型 Facade 可用 `GetConnectionString` / `GetDbConnection` / `GenerateCreateScript`，`SetConnectionString` 明确抛异常；SQL 与异常已接入宿主 `ILoggerFactory`。

## 测试与验收

```sh
# 均从仓库根目录执行
dotnet build SqlSugar.EntityFrameworkCore.slnx                    # 编译（0 警 0 错）
dotnet test                                                       # 默认：SQLite（自建 328 + 官方 3 = 331）
bash run-tests-all-databases.sh                                   # 全量：按库串行启停 compose，自建 332 + 官方 3 = 335
WTA_TEST_ALL_OPTIONAL=1 bash run-tests-all-databases.sh           # 全部可选库：按库串行，自建 344 + 官方 3 = 347
WTA_TEST_DM=1 bash run-tests-all-databases.sh                    # 可选：本地构建达梦镜像并额外启动，自建 334 + 官方 3 = 337
docker load -i KingbaseES_*_Docker.tar                           # 首次：导入金仓官方 Docker 镜像
WTA_TEST_KINGBASE=1 bash run-tests-all-databases.sh              # 可选：自建 334 + 官方 3 = 337
WTA_TEST_DM=1 WTA_TEST_KINGBASE=1 bash run-tests-all-databases.sh # 可选两项，自建 336 + 官方 3 = 339
WTA_TEST_OPENGAUSS=1 bash run-tests-all-databases.sh             # 可选：openGauss（Npgsql 方式），自建 334 + 官方 3 = 337
WTA_TEST_DORIS=1 bash run-tests-all-databases.sh                 # 可选：Doris（官方 all-in-one 镜像），自建 +2
WTA_TEST_SQLSERVER=1 bash run-tests-all-databases.sh             # 可选：SQL Server（官方 2022 Linux 镜像），自建 +2
WTA_TEST_ORACLE=1 bash run-tests-all-databases.sh                # 可选：Oracle（社区免登录镜像），自建 +2
dotnet run --project samples/SqlSugar.EntityFrameworkCore.Sample  # 日常自查
```

SQLite 是行为基准（`EFCore.Sqlite` 是唯一基准），不代表推荐用 SQLite 承载目标场景；全量脚本按库串行执行，每批只启动一个 compose 服务，通过 `WTA_TEST_DBTYPE` 只跑该库的 2 条真连用例，非多库用例与官方规格测试只跑一次；默认覆盖 SQLite / MySQL / PostgreSQL。达梦为可选矩阵：`WTA_TEST_DM=1` 时额外启动 compose 中的 dameng 服务，跑 2 条真连用例；默认与 CI 全量计数不变。镜像由 `docker/dameng/Dockerfile` 从达梦官方 zip 本地构建，标签为 `20261104-r1`，用户与路径参照官方社区教程，不推公开仓库；数据/归档使用容器层临时目录（不声明数据卷，容器重建即重置），口令通过 `DM_SYSDBA_PWD`/`DM_SYSAUDITOR_PWD` 注入（本地默认 `Sysdba001`），正式部署仍需达梦正式 license。已实测默认 331/331、全量 335/335、达梦可选矩阵 337/337、达梦+人大金仓双矩阵 339/339、openGauss / SQL Server / Oracle 可选矩阵 337/337、全部可选库串行矩阵 347/347，全绿、0 警 0 错；宿主仓 `wta9` 的 `backend/tests/Wta.Tests` 在 `sqlite` 与 `sqlsugar-sqlite` 下双跑均 292/292（端到端脚本 `backend/tools/run-backend-integration.ps1`，可选）。sample 关键打印：租户/软删条数、`UpdatedAt.Kind=Utc`、树形子节点、字符串 Include、事务后条数、`ExecuteDelete` 后条数。

人大金仓为可选矩阵：先手动 `docker load -i KingbaseES_V009R002C017B0006_x86_64_Docker.tar` 导入官方镜像 `kingbase_v009r002c017b0006_single_x86_64:v1`，`WTA_TEST_KINGBASE=1` 时 compose 直接引用该镜像并额外跑 2 条真连用例，同时断言 `show database_mode` 为 `oracle`；默认与 CI 全量计数不变。Provider 固定 `MoreSettings.DatabaseModel=DbType.Oracle` 并关闭 `IsAutoToUpper`，调用方需安装 `SqlSugarCore.Kdbndp`。数据使用容器层临时目录（不声明数据卷，容器重建即重置）；compose 默认使用镜像内置 license，可选外挂 `docker/kingbase/license.dat` 的配置已注释，启用时 license 必须与镜像版本匹配，否则报 `productVersion check failed`。该 license 文件已被 `.gitignore` 忽略，当前 C17 镜像已实测 Kingbase 可选矩阵 337/337、达梦+人大金仓双矩阵 339/339。

openGauss 为可选矩阵：走 Npgsql 方式（`DbType.OpenGauss`，无需额外 NuGet 包），`WTA_TEST_OPENGAUSS=1` 时 compose 启动官方完整版镜像 `opengauss/opengauss-server:latest`（当前为 7.0.0-RC3），额外跑 2 条真连用例，默认与 CI 计数不变。RC3 内置 md5 认证（`password_encryption_type=0`），Npgsql 开箱可用；连接串附加 `No Reset On Close=true`（服务端不支持 PG 的 `DISCARD`/`UNLISTEN`），`DisableNvarchar=true`。注意 lite 版 `opengauss/opengauss:7.0.0-RC3.B025` 缺 `libopenblas.so.0` 无法启动，故用 server 完整版。已实测 openGauss 可选矩阵 337/337。

Doris 为可选矩阵：`WTA_TEST_DORIS=1` 时 compose 启动官方 `apache/doris:all-in-one-4.1.3`（FE+BE 单容器，MySQL 协议 `59030`），额外跑 2 条真连用例，默认与 CI 计数不变。镜像内置 root 空口令 healthcheck，不声明数据卷（容器重建即重置）。`DbType.Doris` 被 SqlSugar 内部改写为 `MySql`，Provider 保留原始 `DbType` 处理方言差异：`DisableNvarchar=true`；`AUTO_INCREMENT` 列升宽为 `BIGINT`；因 Doris 不支持 `LAST_INSERT_ID` 且 MySqlConnector 的 `LastInsertedId` 恒为 0，整型主键由客户端生成并通过 `OffIdentity()` 显式写入（多进程同时写同一张表时需业务保证主键空间不冲突）；事务固定连接并直接执行 `BEGIN`/`COMMIT`/`ROLLBACK`（显式事务内只允许 INSERT/UPDATE/DELETE，不能读或执行 DDL）。已实测 Doris 可选矩阵 337/337。

SQL Server 为可选矩阵：`WTA_TEST_SQLSERVER=1` 时 compose 启动官方 `mcr.microsoft.com/mssql/server:2022-latest`（端口 `55330`，接受 EULA，sa 口令仅用于本地测试），额外跑 2 条真连用例，默认与 CI 计数不变。测试用随机数据库隔离，结束时清池并以 `SINGLE_USER WITH ROLLBACK IMMEDIATE` 断开后删库；原始连接使用 `Microsoft.Data.SqlClient`（仅测试工程引用），连接串可用 `WTA_TEST_SQLSERVER_CONNECTION` 覆盖。仓库原有 10 条 `WTA_PROBE_SQLSERVER` 可选探针保留不变。已实测 SQL Server 可选矩阵 337/337。

Oracle 为可选矩阵：`WTA_TEST_ORACLE=1` 时 compose 启动社区免登录镜像 `gvenzl/oracle-free:23.26.4-slim-faststart`（端口 `55521`，服务名 `FREEPDB1`，faststart 变体数据库已展开、适合自动化测试），额外跑 2 条真连用例，默认与 CI 计数不变。Oracle 不支持运行时 `CREATE DATABASE`，Provider 已将其与达梦一样排除显式建库；测试侧用管理员连接创建全大写随机用户作为 schema，结束后清池并 `DROP USER ... CASCADE`。原始连接使用 `Oracle.ManagedDataAccess.Core`（仅测试工程引用），管理员连接串可用 `WTA_TEST_ORACLE_CONNECTION` 覆盖。已实测 Oracle 可选矩阵 337/337。

官方 Specification Tests 默认跑 `CompositeKeyEndToEndTestBase`（3 用例）；未接入基类的阻塞点是 SqlSugar 模型限制（非 public 构造函数、field-only 映射、异型主键），见《已知限制》与《待办》。接入过程反哺的已落地修复：`[NotMapped]`/`Ignore()` 属性不再建列；插入前同步 EF 当前值并按外键依赖排序；投影到无无参构造类型时回退客户端求值；空 `Guid` 主键写回 `Guid.Empty`；`ITypeMappingSource` 注册为 Singleton；自增映射收窄为单列整型主键。

## 能力与限制矩阵

### EF Core 用户可见契约：能力矩阵（实测）

> 按 EF Core 对外契约逐项实测；每项都有用例或探针依据。

**DbSet / ChangeTracker 契约**

| 契约                                                                           | 状态   | 缺口 / 依据                 |
| ------------------------------------------------------------------------------ | ------ | --------------------------- |
| `Add`/`AddRange`/`Update`/`UpdateRange`/`Remove`/`RemoveRange` + `SaveChanges` | ✅     | SqlSugarSaveChangesTests    |
| `Find(id)` / `FindAsync(id)`                                                   | ✅     | 先查跟踪器再访库            |
| `Attach(entity)` + `Entry(e).State = Modified`                                 | ✅     | affected=1                  |
| `Entry(e).Property(x => x.Name).IsModified = true`                             | ✅     | affected=1（只写该列）      |
| `ChangeTracker.Clear()` / `Entry(e).State`                                     | ✅     | SqlSugarDatabaseFacadeTests |
| `CurrentValues` / `OriginalValues` / `GetDatabaseValues`                       | 未验证 | 待评估                      |

**Queryable 运算符**

| 类别                | 能力                                                                                     | 状态                                          | 缺口                     |
| ------------------- | ---------------------------------------------------------------------------------------- | --------------------------------------------- | ------------------------ |
| 过滤/投影/排序/分页 | `Where` `Select` `OrderBy`/`ThenBy` `Skip` `Take`                                        | ✅                                            | —                        |
| 去重                | `Distinct`                                                                               | ✅                                            | —                        |
| 类型                | `Cast<T>`（上转/根类型冗余）                                                             | ✅                                            | —                        |
| 类型                | `Cast<T>`（依赖实体继承的下钻）                                                          | ❌                                            | A                        |
| 类型                | `OfType<T>`（根类型）                                                                    | ✅ 恒等                                       | —                        |
| 类型                | `OfType<T>`（下钻派生类型）                                                              | ❌                                            | A（判别列为影子属性）    |
| 集合运算            | `Union` `Concat`                                                                         | ✅ 下推，含链式展平 + 上方步骤                | —                        |
| 集合运算            | `Intersect` `Except`                                                                     | ❌                                            | A（SqlSugar 无原生支持） |
| 连接                | `Join`                                                                                   | ✅ 支持形状下推 `INNER JOIN`，其余回退        | B                        |
| 连接                | `GroupJoin`                                                                              | ✅ 分组只被聚合消费时下推标量子查询，其余回退 | B                        |
| 连接                | 左连接 `join…into…DefaultIfEmpty()`                                                      | ✅ 支持形状下推 `LEFT JOIN`，其余回退         | B                        |
| 展开                | `SelectMany`（导航/多跳/选择器内投影）                                                   | ✅ 下推为 JOIN                                | B                        |
| 展开                | 非导航 `SelectMany(x => 另一查询)`                                                       | ⚠️ 客户端求值，结果正确                       | B                        |
| 分组                | `GroupBy` + 聚合 / `g.Any` / `HAVING`                                                    | ✅ 下推 `GROUP BY`                            | —                        |
| 序列                | `DefaultIfEmpty()`（独立形状）                                                           | ⚠️ 客户端求值，与 EF 一致                     | B                        |
| 序列                | `Reverse`（有 `OrderBy`）                                                                | ✅ 翻转排序                                   | —                        |
| 序列                | `Reverse`（无排序）                                                                      | ❌                                            | EF 亦报错，非缺口        |
| 序列                | `SequenceEqual`                                                                          | ❌                                            | EF 亦不支持，非缺口      |
| 终止                | `First` `Single` `Count` `LongCount` `Any` `All` `ElementAt` `Sum` `Min` `Max` `Average` | ✅                                            | —                        |
| 终止                | `Queryable.Contains(item)`                                                               | ✅ 实体形状下推单条 SQL；标量投影客户端兜底   | B（标量整表取回）        |
| 终止                | `Last` / `LastOrDefault`                                                                 | ⚠️ 结果正确，整表取回后取末行                 | B                        |
| 子查询              | 谓词内 `Any` / `All`                                                                     | ✅ EXISTS / NOT EXISTS                        | —                        |
| 子查询              | 谓词内 `Contains(可查询)`（单成员投影）                                                  | ✅ EXISTS                                     | 多成员/实体 EF 亦不支持  |
| 投影后过滤/排序     | `Select(...).Where/OrderBy(...)`                                                         | ✅ 可翻译子集安全交换后下推；其余回退         | B                        |
| 异步                | `ToListAsync` 等                                                                         | ✅                                            | —                        |
| 异步                | `AsAsyncEnumerable`                                                                      | ⚠️ 先物化再产出，非真流式                     | C（行为说明，见 #4）     |
| 编译查询            | `EF.CompileQuery` / `CompileAsyncQuery`                                                  | ❌ 明确 `NotSupportedException`               | A                        |

**导航**

| 能力                                                         | 状态                                      | 缺口 |
| ------------------------------------------------------------ | ----------------------------------------- | ---- |
| `Include` / `ThenInclude`（含字符串多级路径）                | ✅                                        | —    |
| 过滤式 `Include(x => x.Nav.Where(pred))`（集合导航）         | ✅ 谓词下推批查子查询；不支持形状明确报错 | —    |
| 跳过导航 / 多对多                                            | ❌ 建表即失败                             | A    |
| 显式加载 `Reference(...).Load()` / `.Collection(...).Load()` | ✅                                        | —    |
| Lazy Loading（`UseLazyLoadingProxies`）                      | ❌ 未注册代理                             | C    |

**模型 / 关系**

| 能力                                                             | 状态                                                                | 缺口                           |
| ---------------------------------------------------------------- | ------------------------------------------------------------------- | ------------------------------ |
| 表/列名、可空性、长度、`HasColumnType`、精度、索引、必填、值转换 | ✅                                                                  | —                              |
| 值生成（自增主键）                                               | ✅ 仅单列整型主键                                                   | 其他生成数值列按客户端真值写入 |
| 默认值（`HasDefaultValue` / `HasDefaultValueSql`）               | ✅ 内联 `DEFAULT`，省略未赋值列并回读；MySQL 字符串 `DEFAULT ('x')` | `byte[]` 不支持；见 #13        |
| 关系（`HasOne`/`HasMany`/`WithOne`/`WithMany`/`HasForeignKey`）  | ✅ 用于 Include/导航下推                                            | —                              |
| 外键约束落库（`FOREIGN KEY` / `ON DELETE`）                      | ✅ Provider 补齐；SQLite 空表重建并开 `foreign_keys`                | —                              |
| 复合外键 / `HasPrincipalKey` / `AlternateKey`                    | ⚠️ 复合键单列可用，多列外键回退                                     | B                              |
| 影子外键/影子键                                                  | ❌ 明确报错                                                         | A                              |
| JSON 列（`ToJson`）                                              | ❌ 明确报错                                                         | A                              |
| Keyless Entity（`HasNoKey`）                                     | 未验证                                                              | 待评估                         |
| 实体继承（TPH/TPT/TPC）                                          | ⚠️ 模型可含继承；判别列相关能力 ❌                                  | A                              |

**Database API 边界**

| API                                                                     | 状态 | 缺口                                                                                                                                               |
| ----------------------------------------------------------------------- | ---- | -------------------------------------------------------------------------------------------------------------------------------------------------- |
| `EnsureCreated` / `EnsureDeleted` / `BeginTransaction` / `ProviderName` | ✅   | —                                                                                                                                                  |
| `Migrate` / `MigrateAsync`                                              | ❌   | C（产品范围：统一 `EnsureCreated`）                                                                                                                |
| `GetConnectionString` / `GetDbConnection` / `GenerateCreateScript`      | ⚠️   | 可用；GenerateCreateScript 仅 SQLite 连库实测，其他方言为 SQL 形状探针；列默认值已由 D4 支持；`SetConnectionString` 明确抛 `NotSupportedException` |
| `ExecuteSqlRaw` / `ExecuteSqlInterpolated` / `DbSet.FromSql*`           | ✅   | `FromSql*` 物化源后客户端求值                                                                                                                      |

### 表达式兼容矩阵（实测）

| 类别      | 表达式                                                                                   | 状态                                      |
| --------- | ---------------------------------------------------------------------------------------- | ----------------------------------------- |
| 字符串    | `StartsWith` / `EndsWith` / `Contains` / `Replace` / `Substring` / `ToLower` / `ToUpper` | ✅                                        |
| 字符串    | `IndexOf(字符串)`                                                                        | ✅ 改写为 `SqlFunc.CharIndexNew(...) - 1` |
| 字符串    | `string.Equals(x, y)` / `x.Trim().Length`                                                | ✅                                        |
| 空值      | `== null` / `!= null` / `??` / `HasValue` / `.Value`                                     | ✅                                        |
| 条件      | `? :`                                                                                    | ✅                                        |
| 日期      | `Year` / `Month` / `Day` / `AddDays` / 日期比较                                          | ✅                                        |
| 数学/数值 | `+ - * / %` / 数值转换 / `Math.Abs`                                                      | ✅                                        |
| 枚举      | 枚举比较                                                                                 | ✅                                        |
| 集合      | 本地集合 `Contains` → `IN`                                                               | ✅                                        |
| 投影      | 匿名类型复合投影                                                                         | ✅                                        |
| 元数据    | `EF.Property<T>(e, "Name")` → 成员访问                                                   | ✅                                        |

`SqlSugarFunctionRewriter` 把 SqlSugar 不认识/写错的 CLR 调用改写为等价 `SqlFunc.*`；`EfPropertyRewriter` 同层执行。

### 与 EFCore.Sqlite 的行为对照（实测）

基准为 `EFCore.Sqlite`；同一份 SQLite 数据、同一查询形状，用例 `SqlSugarEfSqliteParityTests`。

| 形状                               | EF (Sqlite)             | 我们      | 结论             |
| ---------------------------------- | ----------------------- | --------- | ---------------- |
| 多级链 `SelectMany().SelectMany()` | `[1,2,3]`               | `[1,2,3]` | ✅ 一致          |
| 可选中间引用导航                   | `[1,2,3]`               | `[1,2,3]` | ✅ 一致          |
| 投影后再过滤（客户端兜底）         | `[p1,p3]`               | `[p1,p3]` | ✅ 一致          |
| 左连接（下推 `LEFT JOIN`）         | `[1:1,1:2,2:3,3:null]`  | 同        | ✅ 一致          |
| 选择器内再投影                     | ❌ `requires SQL APPLY` | 可运行    | 更宽松，非不一致 |
| 多跳集合选择器                     | ❌ 同上                 | 可运行    | 同上             |

已发现的真实分歧（A 层待修）：查询内**字符串插值/拼接 + 条件表达式**组合与 EF 不一致，如 `$"{p.Id}:{(item == null ? "null" : item.Id.ToString())}"`：EF 输出 `3:null`，我们输出 `3:`。

### 已知限制（后续阶段）

本节是“当前精简实现 ↔ 完善 Provider 目标”的差距清单，不是产品边界承诺。编号保留以便其他章节引用。

1. 写入已支持 Add/Update/Delete（只写修改列、自增回填、并发令牌）与 `ExecuteDelete` / `ExecuteUpdate`（含 `IgnoreQueryFilters`）；自动事务对齐 `AutoTransactionBehavior`（`Never` 不开、`Always` 总开、默认 `WhenNeeded` 多条时开；已有环境事务不重复开）。未支持 Provider 专有 `ExecutionStrategy`；`IRelationalConnection` 已支持（见 #14）。
2. **连接 / 左连接 / 内连接 / GroupJoin 边界**：`SelectMany`（集合导航/多跳（中间引用导航必需或可选）/选择器内投影/展开后引用导航/自引用重复表 ≤2 次）→ `INNER JOIN`；支持形状的 `Join`（单列/复合键、链式/嵌套、同类型自连接、投影后再过滤排序非判空）→ `INNER JOIN`；左连接（含投影前列谓词/排序、实体判空 `where b != null`、复合键、投影后非判空过滤排序）→ `LEFT JOIN`；`GroupJoin` 分组只被聚合消费 → 相关标量子查询（内侧 `Where`、内层过滤器、`IgnoreQueryFilters` 并入子查询）。回退：`GroupJoin` 分组当集合或内侧带 `Select`/其它步骤；左/内连接投影后过滤含“计算表达式与 null 比较”；左连接外层/内层同类型。明确报错：`SelectMany` 影子外键。跳过导航（多对多）尚未支持；`AsSplitQuery()` 当作忽略标记。
3. **投影后过滤/排序**：可翻译子集安全交换（`Select(投影).Where(p)` → `Where(p∘投影).Select(投影)`）后下推单条 SQL；白名单外方法调用、链上 `Skip/Take/Distinct/再次投影` 不改写，保持客户端回退（结果正确，但取回源行后内存处理，扩大读取量）。匿名类型/成员初始化投影已支持。终结算子 `Queryable.Contains` 的标量投影仍整表取回后内存判断，实体形状下推单条 SQL（按主键 `WHERE` + `Any`）。谓词里的集合 `Contains`（`list.Contains(x.Prop)`）已支持（翻译为 `IN`），与终结算子不同。
4. **`AsAsyncEnumerable` 保持先物化**：真流式试过并放弃——`GetAsyncEnumerable` 在 auto-close 结束时 `Ado.Close()` 会丢弃进行中事务；枚举中再查询会关闭仍有 reader 的连接并抛 NRE。`!IsAnyTran()` 条件流式只能规避前者，不能规避后者；重评条件是 SqlSugar 提供不关连接/可配置关闭的流式 API，或底层支持同连接多 reader。
5. 表名/列名映射已支持（含按 DbContext 类型分区 `ConfigId` 的表名前缀）；schema 未映射（`EntityNameService` 未暴露 schema 位）。值转换由 Provider 自行适配；写入成本见 #13。
6. 类型映射为最小实现，仅覆盖标量类型；列类型由 SqlSugar 推导。
7. SqlSugar 连接自动关闭时有偶发空引用，`SqlSugarClientProvider` 已做防御性处理。
8. 测试运行链为 MTP：自建 xunit v3，官方规格测试 xunit v2 + `YTest.MTP.XUnit2`，由根 `global.json` 统一指定；必须在仓库根跑 `dotnet test`。
9. SqlSugar 实体元数据按 CLR 类型 + `ConfigId` 缓存；本库按 DbContext 类型 + `DbType` 设置 `ConfigId`，同一实体跨上下文、跨数据库可安全映射不同表名或列类型。混用未经 Provider 映射的 SqlSugar 客户端时需保证 `ConfigureExternalServices` 一致，或统一经 Provider 写入。
10. 导航加载仅支持普通导航；跳过导航（多对多）建表即失败，影子键/影子外键查询侧明确报错。
11. 全局过滤器：`IgnoreQueryFilters()` 全关，`IgnoreQueryFilters(names)` 只关同名具名过滤器，匿名过滤器不受具名忽略影响。
12. `GroupBy` 聚合投影下推 `GROUP BY`，`GroupBy(...).Where(g => ...)` 下推 `HAVING`；“返回分组本身”与 EF 一致走内存分组。`ToDictionary` 与 `IGrouping` 上的内层 `GroupBy` 都是 `Enumerable` 方法，本就不在 Provider 职责内。
13. 值转换写入成本：有转换器的实体插入是“插入 + 一次 `Updateable` 修正”；更新同时改普通列与转换列是两条 `UPDATE`，自动包事务；仅转换列的更新仍是一条。`HasDefaultValue` 非主键列用临时值生成器，插入省略后按主键回读真实值。
14. `DatabaseFacade` 关系型扩展：`GetConnectionString` / `GetDbConnection` / `GenerateCreateScript` 已支持（GenerateCreateScript 仅 SQLite 连库实测，其他方言为形状探针）；`Migrate` / `MigrateAsync` 明确不做；`ProviderName` 属于已支持项。
15. SQL / 错误日志已接入宿主 `ILoggerFactory`：SQL 用 `Information` 级；SqlSugar 错误走 `Aop.OnError`；Provider 自身异常在查询入口捕获后记录并原样重抛。该钩子不是 EF 官方 `RelationalEventId` 事件，不过 `DbCommandInterceptor`。
16. 查询步骤内导航属性：单层必需外键的引用导航下推为额外 `INNER JOIN`；集合导航 `Any` 在内层谓词不含导航且无全局过滤器时下推为 EXISTS，内层再引用单层必需外键时下推为嵌套 EXISTS。子查询内层再套集合导航、多导航/可选外键、目标表重复、投影后过滤/排序仍回退。
17. 谓词内子查询 `Any` / `All` / `Contains-over-queryable`（单成员投影）已支持，分别重写为 EXISTS / NOT EXISTS / EXISTS；覆盖查询谓词、终止谓词与批量写入谓词。多成员/复杂投影和 `Contains(实体实例)` 明确报 `NotSupportedException`。
18. SQLite 下 `decimal` 保持 SqlSugar 默认 `decimal`（NUMERIC 亲和）：比较/排序/聚合数值语义正确，但 >15 位有效数字丢精度；EFCore.Sqlite 用 `TEXT` 精确存储。完整对齐需数据库特定代码，决定不对齐。
19. SQLite 下 `long` 自增主键不可用：SqlSugar 映射为 `bigint`，而 SQLite `AUTOINCREMENT` 只允许 `INTEGER PRIMARY KEY`，建表失败；Provider 不写方言兜底，`int` 自增不受影响。
20. JSON 列（`ToJson`）未支持：SqlSugar 会把 owned 类型当独立表建、主表无 JSON 列、读回默认值即静默错误；Provider 改为明确报错。重做前提：SqlSugar 支持 JSON 列映射，或改走自建列映射/物化。
21. NULL 列读回保留属性初值：SqlSugar 物化时对 `DBNull` 不赋值；可空列不要给非 null 初值（如 `= string.Empty`），否则数据库 `NULL` 读成初值。Provider 无法区分，故不补偿。
22. 达梦（`DbType.Dm`）：SqlSugar 支持 ORM 映射，但达梦不支持运行时 `CREATE DATABASE`——数据库/实例必须预先存在，Provider 的 `EnsureCreated()` 也不再尝试建库；隔离由调用方按 `SCHEMA=...` 建 schema 实现。可选真连测试用固定库 + 随机 schema，默认不启动达梦容器。
23. 人大金仓（`DbType.Kdbndp`）：按官方建议固定 R6 Oracle 模式，Provider 设置 `MoreSettings.DatabaseModel=DbType.Oracle` 并关闭 `IsAutoToUpper`；调用方需安装 `SqlSugarCore.Kdbndp`。可选真连测试用固定实例 + 随机数据库，默认不启动容器；官方 C17 Docker 镜像需手动导入，默认使用镜像内置 license，外挂配置已注释，已实测 337/337、双矩阵 339/339。
24. openGauss（`DbType.OpenGauss`）：用 Npgsql 方式连接（无需额外 NuGet 包），Provider 设置 `MoreSettings.DisableNvarchar=true`；调用方连接串须附加 `No Reset On Close=true`（服务端不支持 PG 的 `DISCARD`/`UNLISTEN`）。原生方式 `DbType.GaussDBNative` 需 `SqlSugar.GaussDBNativeCore` 与进程级 `InstanceFactory.CustomAssemblies` 注册，本库不采用。可选真连测试用固定实例 + 随机数据库，默认不启动容器；官方完整版镜像 `opengauss/opengauss-server:latest` 内置 md5 认证，已实测 337/337。
25. Doris（`DbType.Doris`）：SqlSugar 内部改写为 `MySql`，Provider 保留原始 `DbType` 做方言处理。`AUTO_INCREMENT` 列必须为 `BIGINT`，窄整型主键自动升宽；Doris 不支持 `LAST_INSERT_ID`、MySqlConnector `LastInsertedId` 恒为 0，因此整型主键由客户端生成并显式写入，多进程写同一张表时需业务保证主键空间不冲突。MySqlConnector 的事务 API 不会回滚 Doris 写入，Provider 改为固定连接并执行字面 `BEGIN`/`COMMIT`/`ROLLBACK`；显式事务内只能写（INSERT/UPDATE/DELETE），不能读或执行 DDL。可选真连测试默认不启动容器，已实测 337/337。
26. SQL Server（`DbType.SqlServer`）：方言分支与 `WTA_PROBE_SQLSERVER` 可选探针原本已存在，本次补齐统一真连矩阵。可选测试使用官方 2022 Linux 镜像、随机数据库隔离与 `Microsoft.Data.SqlClient`；默认不启动容器，原有散布探针保持不变，已实测 337/337。
27. Oracle（`DbType.Oracle`）：与达梦一样不支持运行时 `CREATE DATABASE`，`EnsureCreated()` 不再尝试建库，库/服务名须由连接串指向已存在的 Oracle 实例，schema 由调用方预先创建（测试用随机用户）。可选测试默认不启动容器，已实测 337/337。

## 能力 ↔ 测试对照表（覆盖审计用）

> 新增能力必须在本表登记（见《开发约定》第 3 条）。测试文件均位于 `tests/SqlSugar.EntityFrameworkCore.Tests/`；官方规格测试另在 `tests/SqlSugar.EntityFrameworkCore.SpecificationTests/`。用例列只列代表，完整集合以测试源码为准。

| 能力                                                                                            | 测试文件                                                                                                                                                                                            | 代表用例                                                                                                                                |
| ----------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------- |
| 布尔谓词（`成员 = true` / `= false`）                                                           | SqlSugarNotPredicateProbeTests                                                                                                                                                                      | `裸布尔成员谓词被改写为等于_true`、`取反布尔成员被改写为等于_false`                                                                     |
| 查询运算符（Where/OrderBy/Select/分页/闭包折叠）                                                | SqlSugarQueryTests                                                                                                                                                                                  | `Where_OrderBy_Select_投影返回正确结果`、`闭包变量被折叠为常量`                                                                         |
| 终止符（First/Single/Count/Last/Contains/异步流等）                                             | SqlSugarQueryTests、SqlSugarQueryOperatorTests、SqlSugarMarkerAndTerminalTests                                                                                                                      | `终止运算符行为与_EF_Core_一致`、`编译查询_明确报不支持`                                                                                |
| 聚合（Sum/Min/Max/Average、带过滤）                                                             | SqlSugarQueryOperatorTests                                                                                                                                                                          | `聚合_Sum_Min_Max_Average`、`聚合_带过滤条件`                                                                                           |
| Distinct / Cast（含上下转型链）                                                                 | SqlSugarQueryOperatorTests、SqlSugarCastToBaseTests                                                                                                                                                 | `Distinct_去重`、`上转过滤后下转回实体类型_可用`                                                                                        |
| 投影（匿名/记录/命名/标量、带参构造）                                                           | SqlSugarProjectionTests、SqlSugarProjectionMatrixTests                                                                                                                                              | `投影到带参构造的记录类型`                                                                                                              |
| 投影后再过滤/排序（安全交换 + 回退）                                                            | SqlSugarPushdownDiagnosticsTests、SqlSugarQueryOperatorTests                                                                                                                                        | `投影之后再过滤_已下推`、`投影之后再过滤_含非白名单调用_回退且结果正确`                                                                 |
| 透传标记（AsNoTracking/TagWith/AsSplitQuery 等）                                                | SqlSugarMarkerAndTerminalTests、SqlSugarNavigationAccessTests                                                                                                                                       | `透传标记_IgnoreAutoIncludes_TagWith_AsQueryable`、`AsSplitQuery_当作忽略标记_结果不变`                                                 |
| 变更跟踪（跟踪/不跟踪/IdentityResolution/Clear/Entry）                                          | SqlSugarDatabaseFacadeTests、SqlSugarNavigationAccessTests                                                                                                                                          | `AsNoTrackingWithIdentityResolution_按不跟踪处理`                                                                                       |
| 写入（新增/更新/删除/只写修改列/自增回填）                                                      | SqlSugarSaveChangesTests                                                                                                                                                                            | `新增_回填自增主键并按映射列写入`、`更新_只写入被修改的列`                                                                              |
| 事务（显式/自动/AutoTransaction/并发令牌）                                                      | SqlSugarSaveChangesTests                                                                                                                                                                            | `显式事务_回滚丢弃写入_提交保留写入`、`并发冲突_抛出_DbUpdateConcurrencyException`                                                      |
| 批量写入 ExecuteDelete / ExecuteUpdate                                                          | SqlSugarBulkOperationTests、SqlSugarExecuteUpdateTests                                                                                                                                              | `ExecuteDelete_按过滤条件删除并遵循全局过滤器`、`ExecuteUpdate_常量_捕获变量_列自增_空值`                                               |
| 模型映射（表/列名、[NotMapped]、列属性、空 Guid 主键、ProviderNames）                           | SqlSugarModelMappingTests、SqlSugarNotMappedPropertyTests、SqlSugarColumnFacetTests、SqlSugarFluentFacetTests、SqlSugarIndexAndRequiredTests、SqlSugarEmptyGuidKeyTests、SqlSugarProviderNamesTests | `Fluent_API_声明的表名与列名生效`、`空Guid主键_按原值写入且不被改写`                                                                    |
| 表名前缀（跨 DbContext 不覆盖）                                                                 | SqlSugarTablePrefixProbeTests、GroupJoinTableNamePropagationProbeTests                                                                                                                              | `单上下文_前缀建表名生效_原名表不存在`、`GroupJoin_同一实体类型_跨上下文不同表名_子查询按当前上下文取表名`                              |
| 列长度（正值 → varchar(N)；null/≤0 → text）                                                     | SqlSugarColumnFacetTests                                                                                                                                                                            | `可空性与长度映射到建表语句`                                                                                                            |
| 库/表生命周期（EnsureCreated/EnsureDeleted/索引）                                               | SqlSugarEnsureCreatedTests、SqlSugarMarkerAndTerminalTests、SqlSugarIndexAndRequiredTests                                                                                                           | `EnsureCreated_首次为true_已存在为false`、`唯一索引按模型创建并生效`                                                                    |
| 全局过滤器（默认/具名/匿名/IgnoreQueryFilters/随上下文变化）                                    | SqlSugarQueryFilterTests、SqlSugarNamedQueryFilterTests、SqlSugarFilterShapeMatrixTests                                                                                                             | `具名忽略软删_租户过滤器仍生效`、`过滤器随上下文属性变化_切换租户`                                                                      |
| 导航加载（Include/ThenInclude/隐式/字符串路径）                                                 | SqlSugarIncludeTests、SqlSugarNavigationAccessTests                                                                                                                                                 | `Include_集合导航按外键分组挂载`、`Include_字符串导航名_集合与多级路径`                                                                 |
| Include 子实体跟踪（Unchanged 进跟踪器；无改动不写库）                                          | SqlSugarIncludeTrackingTests                                                                                                                                                                        | `Include集合导航后_无改动保存_不写库且全部为Unchanged`、`AsNoTracking的Include_不跟踪子实体`                                            |
| 过滤式 Include（谓词下推；不支持形状明确报错）                                                  | SqlSugarFilteredIncludeTests                                                                                                                                                                        | `过滤式Include_单谓词_只加载匹配的子项`、`过滤式Include_与全局过滤器叠加`、`过滤式Include_谓词引用外层参数_明确报NotSupportedException` |
| 列默认值（内联 DEFAULT；省略并回读；方言形状）                                                  | SqlSugarDefaultValueTests、SqlSugarGenerateScriptDialectProbeTests                                                                                                                                  | `默认值_落到建表DDL`、`默认值_插入未赋值_落库与实体均为数据库默认值`、`建表脚本_列默认值按方言输出`                                     |
| 连接串 API（Get 返回配置值；Set 明确抛异常）                                                    | SqlSugarConnectionStringTests                                                                                                                                                                       | `GetConnectionString_返回配置的连接串`、`SetConnectionString_明确报NotSupportedException`                                               |
| GenerateCreateScript（外键 + 索引标识符 + 列默认值）                                            | SqlSugarGenerateScriptTests、SqlSugarGenerateScriptDialectProbeTests、SqlSugarDatabaseFacadeTests                                                                                                   | `建表脚本_含外键约束`、`建表脚本_索引与外键标识符按方言翻译`、`关系型FacadeAPI_连接与建脚本均可用`                                      |
| 谓词内子查询（Any/All/Contains-over-queryable + 闸门）                                          | SqlSugarPredicateSubqueryTests、SqlSugarSubqueryRewriterTests、SqlSugarSubqueryRewriterGateTests                                                                                                    | `端到端_All_筛出子项全部满足的父项`、`集合导航Any_内层同一比较含两个导航_原样返回`                                                      |
| SelectMany 下推（集合导航/Where/多跳/内再投影）                                                 | SqlSugarSelectManyAndGroupByTests、SqlSugarMultiHopSelectManyTests、SqlSugarPushdownDiagnosticsTests                                                                                                | `多跳集合选择器_下推为多级INNER_JOIN`、`集合选择器内再投影_下推为JOIN加投影`                                                            |
| 中间可选引用导航与 EF 对照                                                                      | SqlSugarOptionalNavigationParityTests                                                                                                                                                               | `可选中间引用导航_展开_与EF一致`、`可选中间引用导航_多跳展开_与EF一致`                                                                  |
| 引用/集合导航下推（JOIN/EXISTS/嵌套 EXISTS）                                                    | SqlSugarPushdownDiagnosticsTests、SqlSugarPushdownGateFallbackTests、SqlSugarNestedNavigationFallbackTests                                                                                          | `展开后访问引用导航_已下推为JOIN`、`可选外键的引用导航_不回退则丢行_必须回退且结果完整`                                                 |
| GroupBy 下推（聚合/Any/HAVING/内存分组）                                                        | SqlSugarGroupByPushdownTests                                                                                                                                                                        | `GroupBy_Where聚合_下推为HAVING`、`GroupBy_Any下推为条件聚合`                                                                           |
| 左连接（LEFT JOIN 下推 + 回退对照）                                                             | SqlSugarLeftJoinTests、SqlSugarPushdownDiagnosticsTests、SqlSugarFilterShapeMatrixTests                                                                                                             | `左连接_已下推为LEFT_JOIN`、`左连接_投影前带实体判空_已下推`                                                                            |
| 内连接（INNER JOIN 下推 + 回退对照）                                                            | SqlSugarInnerJoinTests、SqlSugarPushdownDiagnosticsTests                                                                                                                                            | `内连接_已下推为INNER_JOIN`、`内连接_投影之后再过滤_回退且结果正确`                                                                     |
| 分组连接（标量子查询 + 回退对照）                                                               | SqlSugarPushdownDiagnosticsTests、SqlSugarGroupJoinFilterTests、SqlSugarEfSqliteParityTests                                                                                                         | `GroupJoin_分组被聚合消费_已下推为标量子查询`、`分组连接_分组物化为集合_与EF一致`                                                       |
| 影子键 / 影子外键（明确报错）                                                                   | SqlSugarShadowKeyTests                                                                                                                                                                              | `影子外键_SelectMany_明确报NotSupportedException`                                                                                       |
| 集合运算（Union/Concat 下推 + 链式）                                                            | SqlSugarSetOperationTests、SqlSugarSetOperationSqlShapeTests                                                                                                                                        | `Union_去重_下推为UNION_结果正确`、`Union_链式_展平后结果正确`                                                                          |
| Reverse（有序翻转）                                                                             | SqlSugarReverseTests                                                                                                                                                                                | `Reverse_有序_结果倒序`、`Reverse_多级排序_逐级翻转`                                                                                    |
| 值转换（枚举/DateTime→UTC/查询参数）                                                            | SqlSugarValueConversionTests、PgEnumFilterProbeTests、SqlSugarInsertEnumCoercionProbeTests                                                                                                          | `枚举按转换器以字符串存储并读回`、`按枚举过滤走转换后的字符串`、`按枚举集合过滤`                                                        |
| 终结算子 Contains（实体按主键下推；标量兜底）                                                   | SqlSugarContainsPushdownTests                                                                                                                                                                       | `Contains实体_下推为单条SELECT且结果正确`、`Contains标量投影_仍可用`                                                                    |
| 关自动开连接（IsAutoCloseConnection=false）                                                     | SqlSugarAutoCloseTests                                                                                                                                                                              | `关闭自动开连接_连接保持打开且复用同一实例`、`关闭自动开连接_枚举期间再查询不报错`                                                      |
| decimal 行为（SQLite 数值亲和 + 超大精度特征化）                                                | SqlSugarDecimalTests                                                                                                                                                                                | `decimal_比较排序聚合_数值语义正确`、`decimal_超大精度值_受SQLite数值亲和限制_特征化`                                                   |
| 非导航 SelectMany（客户端求值，与 EF 一致）                                                     | SqlSugarNonNavigationSelectManyTests、SqlSugarNonNavigationSelectManyParityTests                                                                                                                    | `非导航SelectMany_交叉与相关_与EF一致`                                                                                                  |
| 显式加载（Collection/Reference Load）                                                           | SqlSugarExplicitLoadingTests                                                                                                                                                                        | `显式加载_集合导航_可用`、`显式加载_引用导航_可用`                                                                                      |
| 端到端 schema 约束（真实 backend 模型）                                                         | `backend/tests/Wta.Tests/Identity/SchemaConstraintTests.cs`                                                                                                                                         | `建库含外键约束与唯一索引`                                                                                                              |
| 外键约束落库 + 级联 + 非法引用被拒                                                              | SqlSugarForeignKeyTests                                                                                                                                                                             | `外键约束_已落到DDL_含级联`、`外键_数据库级级联删除_生效`                                                                               |
| JSON 列明确报错                                                                                 | SqlSugarJsonColumnTests                                                                                                                                                                             | `JSON列_明确报NotSupportedException`                                                                                                    |
| 宿主用法等价（Guid/枚举/UTC/过滤器/乐观锁/树/分页）                                             | SqlSugarHostUsageTests                                                                                                                                                                              | `查询_软删与租户过滤器默认生效_IgnoreQueryFilters取回全部`、`树形_自引用_Include子节点`                                                 |
| 多对多（跳过导航建表失败，特征化）                                                              | SqlSugarSkipNavigationTests                                                                                                                                                                         | `跳过导航_建表即失败_特征化`                                                                                                            |
| A 行审计（Intersect/Except 明确报错）                                                           | SqlSugarARowAuditTests                                                                                                                                                                              | `Intersect与Except_明确报错`                                                                                                            |
| 独立 DefaultIfEmpty（空集补一行）                                                               | SqlSugarDefaultIfEmptyTests                                                                                                                                                                         | `DefaultIfEmpty_与EF一致_实体与标量投影`                                                                                                |
| decimal 与 EF 对照                                                                              | SqlSugarDecimalParityTests                                                                                                                                                                          | `decimal_常规值_与EF完全一致`、`decimal_超大值_我们丢精度_特征化`                                                                       |
| 精度映射（HasPrecision → decimal(p,s)）                                                         | SqlSugarHasPrecisionTests                                                                                                                                                                           | `HasPrecision_建表DDL与实际列类型_落到decimal精度`                                                                                      |
| 自增列类型（long 自增在 SQLite 建表失败）                                                       | SqlSugarIdentityTypeTests                                                                                                                                                                           | `Long自增主键_SQLite_建表失败_特征化`                                                                                                   |
| 数据库 Facade（ProviderName / ChangeTracker）                                                   | SqlSugarDatabaseFacadeTests                                                                                                                                                                         | `Database_ProviderName_非空且并非sqlserver`                                                                                             |
| 原始 SQL（ExecuteSqlRaw/Interpolated/异步）                                                     | SqlSugarRawSqlTests                                                                                                                                                                                 | `ExecuteSqlRaw_与ExecuteSqlInterpolated_可用`                                                                                           |
| FromSql（含后续组合）                                                                           | SqlSugarFromSqlTests                                                                                                                                                                                | `FromSqlRaw_与FromSqlInterpolated_及后续组合_可用`                                                                                      |
| OfType / 实体继承（根类型恒等、下钻明确报错）                                                   | SqlSugarInheritanceTests                                                                                                                                                                            | `OfType_根类型_恒等可用`、`OfType_派生类型_明确报NotSupportedException`                                                                 |
| 外部连接 + 共享事务                                                                             | SqlSugarSharedTransactionTests                                                                                                                                                                      | `AdoNet与EFCore_共用一个事务_提交`、`AdoNet与EFCore_共用一个事务_回滚`                                                                  |
| 关系型 Facade（连接 + 建表脚本）                                                                | SqlSugarDatabaseFacadeBoundaryTests                                                                                                                                                                 | `关系型FacadeAPI_连接与建脚本均可用`                                                                                                    |
| 表达式翻译矩阵                                                                                  | SqlSugarExpressionMatrixTests                                                                                                                                                                       | `表达式矩阵_已支持的形状结果正确`、`表达式矩阵_未支持的形状_明确报错`                                                                   |
| EF 官方行为对照                                                                                 | SqlSugarEfSqliteParityTests                                                                                                                                                                         | `EF支持的形状_结果与我们一致`、`回退与边界形状_与EF对照`                                                                                |
| 异步流（含 SqlSugar 缺陷特征化）                                                                | SqlSugarPushdownDiagnosticsTests、SqlSugarQueryTests                                                                                                                                                | `异步流枚举中再次查询_不报错`、`事务内_异步流读不丢写入`                                                                                |
| 宽模型建库（多实体/复合主键/外键/唯一索引/精度/枚举）                                           | SqlSugarWideModelEnsureCreatedTests                                                                                                                                                                 | `宽模型_一次建全表_二次调用返回false`                                                                                                   |
| 物化路径等价（ToListAsync/GetAsyncEnumerable/EF）                                               | SqlSugarMaterializationEquivalenceTests                                                                                                                                                             | `两条物化路径_同查询结果等价`                                                                                                           |
| SaveChanges 失败异常契约（DbUpdateException + 回滚）                                            | SqlSugarSaveChangesTests                                                                                                                                                                            | 自动事务失败整体回滚 / `Never` 时残留部分写入                                                                                           |
| 真连多库 CRUD/事务矩阵（SQLite/MySQL/PG；达梦/人大金仓/openGauss/Doris/SQL Server/Oracle 可选） | SqlSugarMultiDatabaseTests                                                                                                                                                                          | `三方数据库_增删改查与值转换真实落库`、`三方数据库_事务回滚后数据不存在`                                                                |
| 官方规格测试                                                                                    | `…SpecificationTests/`                                                                                                                                                                              | `CompositeKeyEndToEndTestBase` 3 个用例                                                                                                 |

## 参考资料缓存（`.refs`，不入库）

官方源码缓存在仓库根 `.refs`（已 gitignore）。主参考：`EFCore.Sqlite.Core` + `EFCore.Relational`（行为口径/生命周期/建表/值生成）；`EFCore.InMemory` 仅看实现形态，不作行为基准。SqlServer / Npgsql 属“重写 `QuerySqlGenerator`、接入关系型查询管线”的范本，本项目只借鉴服务注册与分层。

```sh
git clone --depth 1 --filter=blob:none --sparse --branch v10.0.12 https://github.com/dotnet/efcore .refs/efcore
git -C .refs/efcore sparse-checkout set src/EFCore src/EFCore.InMemory src/EFCore.Relational src/EFCore.Sqlite.Core "test/EFCore.InMemory.FunctionalTests/TestUtilities" "test/EFCore.Specification.Tests/TestUtilities"
git clone --depth 1 --filter=blob:none --sparse https://github.com/DotNetNext/SqlSugar .refs/sqlsugar
git -C .refs/sqlsugar sparse-checkout set Src/Asp.NetCore2/SqlSugar
```

## 待办（TODO）

### 缺口分层（判定口径）

先问两个问题：**在 `Queryable` 还是 `Enumerable` 上？在表达式树内还是树外？** 树外不是查询形状，不进 A/B。

1. `Enumerable` 方法（`ToDictionary`、`ToList`、`g.GroupBy(...)` 等）在表达式树之外，不是翻译责任。
2. 树外项按“调用方行为”看待，不进 A/B/C。
3. 树内项用 `EFCore.Sqlite` 基准比对：EF 也报错/不支持 → 不是缺口；EF 支持、我们抛错或结果错 → **A**；EF 支持、我们回退但结果正确 → **B**。

**反例（历史教训）**：不把 `ToDictionary`/嵌套分组当查询形状；不只按 grep 频次下结论；不把错误目录跑出的测试当工程缺陷；静默吞掉不支持能力（D2/D5/D6）比直接抛错危险。

### 被回退待重做的能力（D1–D7）

曾在 `abf92be` 实现并在 `26c48b3` 整体回退；当前 D1–D7 均已逐项重做、**不要整批 cherry-pick**（历史实现可用 `git show abf92be` 查阅）。

- **D1 Include 子实体跟踪**：已修复，按 `Unchanged` 跟踪后挂载；`SqlSugarIncludeTrackingTests` 4 条启用。
- **D2 过滤式 Include**：已修复，谓词下推批查子查询，不支持形状明确报错；`SqlSugarFilteredIncludeTests` 9 条启用。
- **D3 更新路径值转换**：已修复，非枚举转换列按 provider 值拆出 `SetColumns`，多命令自动包事务；`SqlSugarValueConversionTests` 5 条启用。
- **D4 列默认值**：已修复，列定义内联 `DEFAULT`、省略未赋值列并回读；`SqlSugarDefaultValueTests` 5 条 + 方言探针 2 条启用。
- **D5 `SetConnectionString`**：已修复，getter 返回配置值，setter 明确抛 `NotSupportedException`（消息含“连接串”）；核实 EF Core 10 正常流程不写该 setter，只有显式 `Database.SetConnectionString` 或 `dotnet ef --connection` 会触发；`SqlSugarConnectionStringTests` 2 条启用。
- **D6 `GenerateCreateScript` 增强**：已修复，外键 clauses 复用、索引标识符走 SqlBuilder 翻译；`SqlSugarGenerateScriptTests` 2 条启用。
- **D7 可空转换列读回**：已修复（提交 `88aa022`），`Nullable.GetUnderlyingType(ProviderClrType)` 后判断；`SqlSugarValueConversionTests` 中 `可空转换列_直接读库_Kind为Utc` 活跃。

### 矩阵表达不了的其他待办（非能力项）

- 多方言建表契约（FK / 唯一索引）尚未做系统目录级验证；库侧仍只有 SQL 形状断言。
- schema 映射（SqlSugar `EntityNameService` 未暴露 schema 位）。
- 官方测试扩展：`StoreGeneratedTestBase` / `BuiltInDataTypesTestBase` / `DataBindingTestBase` / `NorthwindQueryTestBase`；阻塞于 SqlSugar 模型限制（非 public 构造函数、field-only 映射、异型主键）。
- `ExecutionStrategy` 专有策略 / 级联删除与关系修复边界（C 层）。
- `IsAutoCloseConnection=false` 更极端的并发/长事务仍未测；`AsAsyncEnumerable` 保持先物化，结论不再待办（见 #4）。
- Doris 客户端主键仅保证进程内递增；多进程同表写入的唯一性需业务保证，待 Doris 提供 `LAST_INSERT_ID` 等价能力后再改回数据库生成。

### 已搁置（太复杂，暂不做；给出重做前提）

- **`Intersect` / `Except`（A）**：SqlSugar 无原生运算符，需 `EXISTS`/`NOT EXISTS` 改写且实体操作数按全部列比较。前提：先定生成策略并加可判别断言。
- **`OfType<派生类型>` 下钻 / 实体继承多态（A）**：需把 TPH 判别列（影子属性）映射为真实列并按行物化具体类型。前提：SqlSugar 支持按行选类型或自建物化器。
- **影子键 / schema 映射（A / 非能力项）**：影子属性无 CLR 属性，`EntityNameService` 未暴露 schema 位。前提：SqlSugar 暴露扩展点或改走自建列映射/物化。
- `Cast<T>` 依赖实体继承的下钻形状随 `OfType` 一并搁置，同样报明确异常。
