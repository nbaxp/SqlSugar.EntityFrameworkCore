# SqlSugar EF Core Provider（`SqlSugar.EntityFrameworkCore`）

## 项目概览

**目标**：做一个完善的 EF Core Provider，让 EF Core 能访问 SqlSugar 支持、但 EF Core 缺少成熟 provider 的数据库。

**当前实现**：精简版——只替换 EF 内部的 `IQueryCompiler` 接管查询执行与 `SaveChanges`，未实现完整的 EF 关系型 Provider 契约；查询形状按《能力矩阵》部分下推为 SQL、部分回退客户端求值、部分明确报错。

**不建议**：EF Core 已有成熟 provider 的数据库（SQLite、SQL Server、PostgreSQL 等），不建议使用本库。

包名 / 命名空间 / 程序集名均为 `SqlSugar.EntityFrameworkCore`（`net10.0`）。

- 库：`src/SqlSugar.EntityFrameworkCore`
- 测试：`tests/SqlSugar.EntityFrameworkCore.Tests`（xunit v3 + Microsoft.Testing.Platform）
- 官方规格测试：`tests/SqlSugar.EntityFrameworkCore.SpecificationTests`（xunit v2 + `YTest.MTP.XUnit2`）

包版本由根 `Directory.Packages.props` 中央管理；测试运行器由根 `global.json` 固定为 MTP，统一在**仓库根**执行 `dotnet test`（测试工程目录内不放 `global.json`，裸跑会落到 VSTest 并报 MTP 冲突）。

## 快速开始

```csharp
services.AddDbContext<AppDbContext>(options =>
    options.UseSqlSugar("Server=localhost;Database=app;Uid=root;Pwd=***", DbType.MySql));
```

`UseSqlSugar` 共四个重载：`(string connectionString, DbType dbType = DbType.Sqlite, bool isAutoCloseConnection = true)` 及其强类型 `DbContextOptionsBuilder<TContext>` 版本；`(DbConnection connection, DbType dbType = DbType.Sqlite)` 及其强类型版本（**外部连接**：由调用方持有、Provider 不自动关闭，可与 ADO.NET 共用同一连接/事务）。数据库类型直接用 SqlSugar 的 `DbType`，SqlSugar 新增方言时本库无需改代码、无需发版。示例仅演示用法；选库遵循上节“不建议”规则。

建表统一走 `Database.EnsureCreated()`；**不提供 EF Migrations**（产品范围决策）。

可运行示例见 `samples/SqlSugar.EntityFrameworkCore.Sample`（默认 SQLite 临时文件，`SAMPLE_DBTYPE` / `SAMPLE_CONNECTION` 可切目标库）。

> **开发约定（强制，2026-10-08 确立）**
>
> **每新增/修改一个能力，必须同时落地对应测试，缺了就补**——否则会出现“声称改好、已提交，一用就错”的问题。具体要求：
>
> 1. **正向**用例断言结果正确；**反向/闸门**用例断言降级行为（回退后结果仍正确，或明确报错）。
> 2. **下推类改动必须有可判别的“确实下推了”断言**：用 SQL 日志判形状（单条 SELECT / 含 JOIN / 含 EXISTS），或用变更跟踪判“源实体未被物化”。
> 3. **提交前跑全量** `dotnet test`（在**仓库根**执行、不带任何参数，覆盖三个工程），当前 **288 + 3** 全绿、解 0 警 0 错。
> 4. **文档同步**：新增能力后要回头更新本文档的“已支持 / 不可下推 / 待办”列表——否则文档会自相矛盾。
> 5. **按能力名 grep 测试目录不能当作覆盖证据**（会有假阴性，如 `HasMaxLength` 由 DDL 断言覆盖）；以“真实用例 + 断言”为准。
> 6. 覆盖审计方法：按能力枚举 → 找“文档列为已支持但测试零命中”的项 → **逐条核实实现与真实覆盖** → 补测。**每个能力的对应测试登记在《能力 ↔ 测试对照表》（见下）。**
> 7. **数据库特定代码只允许出现在 `SqlSugarDialect`**（唯一例外：`SqlSugarProviderNames` 的 provider 名解析、`SqlSugarOptionsExtension` 的 `DatabaseType` 配置字段）。审计方法：grep 全库 `DbType.` 分支与原始方言 SQL（`sqlite_master` / `PRAGMA` / 引号字面量），确认没有漏出方言文件，发现即收敛（并删掉不再被引用的死代码）。最近一次审计 2026-10-10：已收敛。

> **文档范围**：本文只描述**当前实现**（实现要点 / 能力矩阵 / 已知限制 / 待办）。接入点是替换 **`IQueryCompiler`（EF 内部 API）绕过 EF 查询管线**，SQL 生成与结果物化交给 SqlSugar；早期《原始规划》已移除（与实际路线不符，且容易误导）。

## 主要参考资料

- EF Core Provider 开发：https://learn.microsoft.com/en-us/ef/core/providers/writing-a-provider
- EF Core 源码：https://github.com/dotnet/efcore
- EF Core Relational：https://github.com/dotnet/efcore/tree/main/src/EFCore.Relational
- SQL Server Provider：https://github.com/dotnet/efcore/tree/main/src/EFCore.SqlServer
- Npgsql Provider：https://github.com/npgsql/efcore.pg
- EF Core Specification Tests：https://github.com/dotnet/efcore/tree/main/test/EFCore.Relational.Specification.Tests
- SqlSugar 源码：https://github.com/DotNetNext/SqlSugar

---

## 实现设计

目标是完整 Provider；本节描述的是**当前已实现子集**，与目标的差距见《已知限制》与《待办》。

### 目录结构

```text
src/SqlSugar.EntityFrameworkCore/                       Provider 库（net10.0）
tests/SqlSugar.EntityFrameworkCore.Tests/               xunit v3 + MTP
tests/SqlSugar.EntityFrameworkCore.SpecificationTests/  官方 Specification Tests（xunit 2.x + YTest.MTP.XUnit2）
```

### 实现要点

- **接入点**：替换 EF Core 的 `IQueryCompiler`。该接口位于 `Microsoft.EntityFrameworkCore.Query.Internal`，是 EF 的**内部 API**——虽然可访问可替换，但**并非公开稳定的扩展点**，不承诺跨版本兼容（使用它需抑制 `EF1001` 警告，本项目已在 csproj 中 `NoWarn`）。`EntityQueryProvider` 通过 `IQueryCompiler` 执行查询（该服务由内部容器注入 `EntityQueryProvider`，而 `InternalDbSet` 只是 `DbSet` 的实现类型）。本 Provider 替换 `IQueryCompiler` 后，该 `DbContext` 中由 EF `EntityQueryProvider` 执行的 LINQ 查询都会进入本 Provider，在 EF 翻译/编译管线之前被接管，业务代码无需改动。
- **Provider 契约**：注册本条路线（**自建 SQL 执行层 + 替换 `IQueryCompiler`**）下必须补齐的服务：`IDatabaseProvider`、`LoggingDefinitions`、`IDatabase`、`IDatabaseCreator`、`IDbContextTransactionManager`、`ITypeMappingSource`（Singleton）、`IValueGeneratorSelector`、`SqlSugarClientProvider`，两个占位工厂 `IQueryableMethodTranslatingExpressionVisitorFactory` / `IShapedQueryCompilingExpressionVisitorFactory`（查询不走 EF 翻译/编译管线，故实现为抛异常），以及**关系型 Facade 补丁** `IRelationalConnection`（`SqlSugarRelationalConnection`）/`IRelationalDatabaseCreator`（`SqlSugarRelationalDatabaseCreator`）/`IRawSqlCommandBuilder`/`IRelationalCommandDiagnosticsLogger`/`IDatabaseFacadeDependencies`（使 `Database.GetConnectionString()` / `GetDbConnection()` / `GenerateCreateScript()` 可用）。
  说明：这是**类库内实际注册的全部服务**（见 `AddEntityFrameworkSqlSugar`）。因为未注册 `EFCore.Relational` 那套关系型服务（`IRelationalConnection`、`IRelationalTypeMappingSource`、迁移等），EF 运行时会按“非关系型”那套契约来解析本 Provider；但**目标数据库与 SqlSugar 本身都是关系型的**，所以行为口径一律以 `EFCore.Sqlite` / `EFCore.Relational` 为准（InMemory 不能当基准，它不生 SQL、无事务/约束语义）。
- **表达式翻译**：解析 EF 查询表达式树 → 元素类型 + 有序运算符 + 终止运算符 → 反射映射到 `ISugarQueryable<T>` 的 `Where / OrderBy / OrderByDescending / Select / Skip / Take` 与 `ToListAsync / FirstAsync / SingleAsync / CountAsync / AnyAsync`。
- **闭包折叠**：`SqlSugarExpressionEvaluator` 把 lambda 中与查询参数无关的子树折叠为常量，使 SqlSugar 表达式解析器只面对参数与常量。
- **SQL 生成与执行**：完全交给 SqlSugar。
- **模型映射**：`SqlSugarModelMapping` 读取 EF 模型的 `Relational:TableName` / `Relational:ColumnName` 注解及 `[Table]` / `[Column]` 特性，经 `ConfigureExternalServices.EntityNameService` / `EntityService` 注入 SqlSugar，因此 `ToTable` / `HasColumnName` 与特性映射均生效；无映射时沿用 SqlSugar 命名约定。精度取模型的 `Precision` / `Scale` 注解（EF 10 命名，旧的 `Relational:Precision` 读不到）映射为 `decimal(p,s)`。
- **建库建表**：`SqlSugarDatabaseCreator` 基于 EF 模型调用 SqlSugar CodeFirst，故 `context.Database.EnsureCreated()` 可用（同样遵循上述映射，包括主键与自增）；EF 的 `HasIndex`（含唯一索引）由 `DbMaintenance.CreateIndex` 显式创建（SqlSugar CodeFirst 不会自行建索引，索引名默认推导为 `IX_表_列...`，已存在则跳过）。
- **写入**：`SqlSugarDatabase.SaveChanges` 把 EF 的变更条目交给 `SqlSugarUpdateExecutor`：Added → `Insertable`（自增主键回填到实体）、Modified → `Updateable` + `SetColumns`（**只写被修改的列**）、Deleted → `Deleteable`；WHERE 由主键 + 并发令牌的**原值**构成，0 行受影响时抛 `DbUpdateConcurrencyException`。
- **事务**：`SqlSugarTransactionManager` / `SqlSugarDbContextTransaction` 把 EF 事务映射到 SqlSugar Ado（`BeginTran`/`CommitTran`/`RollbackTran`，含异步），Dispose 未提交时隐式回滚；多行保存且无活动事务时 `SaveChanges` 自动包裹事务。
- **变更跟踪**：查询结果默认注册进 EF `ChangeTracker`（含标识解析：同主键复用已跟踪实例），使「查询 → 改属性 → SaveChanges」与原生 Provider 一致；`AsNoTracking` 等标记跳过跟踪。
- **值转换**：`SqlSugarValueConversion` 处理 EF 的 `HasConversion`（主项目用全局配置给**所有枚举**配了 `HasConversion<string>()`、给所有 `DateTime` 配了 UTC 双向转换，因此这是存储格式兼容的必需项）。读侧：物化后把 provider 值转回模型值（仅当当前值确为 provider 类型时，因 SqlSugar 已能自行把字符串列读成枚举）；写侧——枚举：模型里**所有**枚举都映射为字符串时，Provider 给 SqlSugar 开 `MoreSettings.TableEnumIsString`，插入即**按字符串一步写入**（不再需要事后补 UPDATE）；写侧——其余转换（如 DateTime→UTC）：SqlSugar 无对应开关，插入后仅在**转换值确实变化**时才补一条 `Updateable`（已是 UTC 的 DateTime 与原值相同 → 不补；null → 不补）。
  原因（AOP 实测，见 `SqlSugarInsertEnumCoercionProbeTests`）：SqlSugar 默认按实体属性类型把枚举 `Convert.ToInt64` 成数字；**字典插入（`Insertable(Dictionary)`）也不行**——它内部 `DeserializeObject<T>` 反序列化成实体后再走普通实体插入，照样强转。
  查询侧：谓词里与“带转换器的属性”比较的常量/闭包值，由 `SqlSugarValueConversionRewriter` 在查询引擎里（常量折叠**之后**）转成 provider 值——否则 SqlSugar 按值的运行时类型定型参数，PostgreSQL 严格比较直接报 `42883 operator does not exist: character varying = integer`；SQLite/MySQL 会隐式强转，故此前未暴露（SQLite 上枚举过滤会静默返回空）。枚举→字符串在表达式树里无合法转换，改写器把比较两侧装箱到 `object`，SqlSugar 解析时会剥掉 `Convert` 还原成“列 = 参数”。
  补充：**枚举集合**（`list.Contains(x.Status)`）在开关开启时由 SqlSugar 的 `ContainsArray` 自动转字符串，无需改写（实测 `按枚举集合过滤`）。
  实现上，**读取回转换**按模型缓存一份“每个 CLR 类型需回转换的属性”计划，避免逐行反射与转换器查找；`TableEnumIsString` 开关的判定也按模型缓存。
- **布尔谓词**：裸布尔成员（如 `Where(t => t.Enabled)`）改写成 `成员 = true`、`!成员`（如软删过滤器 `!o.IsDeleted`）改写成 `成员 = false`（含 `&&`/`||` 递归；排除 `HasValue`，它由 SqlSugar 翻成 `IS (NOT) NULL`），由 `SqlSugarBooleanNotRewriter` 完成——**SQL Server 没有布尔类型**，`NOT <bit 列>` 非法（SQLite/MySQL/PG 允许，故此前未暴露）。
- **GroupBy 下推为 GROUP BY**：`SqlSugarGroupByPlanBuilder` 把 `GroupBy(key).Select(g => ...)` 改写为 SqlSugar 的 `GroupBy` + `SqlFunc.Aggregate*`（`g.Key` 还原为键表达式，`g.Count()/LongCount/Sum/Min/Max/Average` → `AggregateCount/Sum/Min/Max/Avg`）；投影之后的排序按键**改写回实体表达式**（在 GROUP BY 之后、SELECT 之前生效），Skip/Take/Distinct 作用于分组结果。
  参照实验（EF Core 10 + SQLite 实测）：聚合投影形态 EF 生成 `GROUP BY`；而**返回分组本身**（`GroupBy(...).ToList()`）EF 也只是取回按键排序的行后**在内存分组**——本 Provider 与之一致。
- **SelectMany 下推为 JOIN**：`SqlSugarJoinPlanBuilder` 解析 SelectMany 链（集合导航 / `Nav.Where(...)`），换成 SqlSugar 的 `InnerJoin<T>`；`SqlSugarQueryState` 携带**别名参数**，使后续 `Where`/`Select`/`OrderBy`/`Skip`/`Take` 直接作用于 JOIN 后的列（JOIN 链未投影时在终端前自动投影**元素别名**）。**“元素别名”是显式的**：`SqlSugarJoinPlan.ElementAliasIndex` / `SqlSugarQueryState.ResultAliasIndex`——普通 SelectMany 展开时它等于最后一个别名，也是 **LEFT JOIN / 内连接**（元素可指定为某一别名）共用的地基。**已支持的选择器形状**：集合导航、`Nav.Where(pred)`、**多跳链**（中间过**引用导航**（必需或可选，如 `ur.Role.RolePermissions`、`p.OptItem.SubItems`））、以及**集合选择器内再投影**（`Nav.Where(pred).Select(proj)`，支持内层+外层混合投影——外层参数通过 `SqlSugarQueryStep.CapturedAliases` 绑到别名）。仍回退的形状：影子外键；链上同一类型出现 **3 次以上**（防回环/别名爆炸）。
  可选中间引用导航用 **INNER JOIN**：`SelectMany` 对“中间为空”本就不产出行（EF 实测同）。
- **外键约束**：SqlSugar CodeFirst 只建列、**不生成 `FOREIGN KEY`**（`IDbMaintenance` 无 FK API）→ Provider 按 EF 模型**补齐**：建表后注入 `FOREIGN KEY ... REFERENCES ... [ON DELETE ...]`（`DeleteBehavior` → `CASCADE`/`RESTRICT`/`SET NULL`，Client* 系不落库）。**SQLite 不支持给已建表补 FK** → 对**刚建的空表**用原 DDL（附 FK 子句）重建（事务内 `DROP`+`CREATE`；**不能用 `ALTER TABLE RENAME`**——SQLite 的 RENAME 会**连带改写其它表里对该表的 FK 引用**，之后 DROP 会留下悬空引用）；并在 SQLite 上开启 `foreign_keys`（连接串 `Foreign Keys=True`）。实测 `SqlSugarForeignKeyTests`。
- **集合运算下推**：`Union` → `UNION`（去重）、`Concat` → `UNION ALL`（保留重复）——各操作数分别构建后合并为一条 SQL（`SqlSugarQueryEngine` 的 SetOperation 路径，`CombineSetOperation`），并支持集合运算**上方**的 `Where`/`OrderBy`/`Select` 等（SqlSugar 把集合运算包成 `SELECT * FROM (...) unionTable` 后再应用步骤，语义正确），以及**链式展平**（`Union(Union(a,b),c)` → 操作数 [a,b,c]）。支持实体与标量投影两种操作数；混用 `Union`/`Concat` 暂不支持。`Intersect`/`Except` SqlSugar 无原生支持，未做（**搁置**）。
- **独立 `DefaultIfEmpty`**：`DefaultIfEmpty()`（非 `join … into … DefaultIfEmpty()` 形态）由 Provider **整链客户端求值**（源物化后由 LINQ-to-Objects 求值）——SqlSugar 无法表达“空则补一行默认值”。空集时补一行 `default`（实体为 `null`），与 EFCore.Sqlite 一致（实测 `SqlSugarDefaultIfEmptyTests`）。
- **原始 SQL**：`Database.ExecuteSqlRaw` / `ExecuteSqlInterpolated`（含异步）经自定义 `SqlSugarRawSqlCommandBuilder`（`IRawSqlCommandBuilder`）与 `SqlSugarRelationalCommand`（`IRelationalCommand`）把 EF 的 `{0}`/`{1}` 位置占位符绑定为 SqlSugar `@p0`/`@p1` 后交给 `Ado` 执行（返回受影响行数）。`DbSet.FromSqlRaw` / `FromSqlInterpolated`：引擎识别 `FromSqlQueryRootExpression`，从原始 SQL 物化源，后续 `Where/Select/OrderBy` 等由 LINQ-to-Objects 求值（结果正确；未拼进 SQL——SqlSugar `SqlQueryable<T>` 不支持参数，故走客户端求值兜底）。
- **`Reverse`（有序）下推**：`Reverse` 翻转已有排序（`OrderBy`↔`OrderByDescending`、`ThenBy`↔`ThenByDescending`）；无排序时抛明确异常（与 EF 一致）。
- **外部连接与共享事务**：`UseSqlSugar(DbConnection)` 采用外部连接（不自动关闭，由调用方持有）；`Database.UseTransaction(DbTransaction)` 让 SqlSugar 采用外部事务（不 commit/rollback，由调用方负责）——使 **ADO.NET 与 EF Core 在同一连接/事务**中共存（实测 `SqlSugarSharedTransactionTests`）。采用外部连接时 Provider **不** dispose 客户端（否则会关闭调用方连接、提前结束其事务）。
- **关系型 Facade（连接 + 建表脚本）**：Provider 额外注册 `IRelationalConnection`（`SqlSugarRelationalConnection`，把 SqlSugar 的 `Ado.Connection` 暴露为 EF 连接）、`IRelationalDatabaseCreator`（`SqlSugarRelationalDatabaseCreator`，`GenerateCreateScript` 复用 SqlSugar CodeFirst 的列映射与 DDL 模板 + 补索引）、`IRawSqlCommandBuilder`（占位）、`IRelationalCommandDiagnosticsLogger` 与关系型 `IDatabaseFacadeDependencies`，使 `Database.GetConnectionString()` / `GetDbConnection()` / `GenerateCreateScript()` 可用。为此 Provider 库新增了对 `Microsoft.EntityFrameworkCore.Relational` 的包引用（仅为接口/日志类型，**不启用** EF 关系型查询管线）。
- **客户端求值兜底**：`GroupBy` 这类 SqlSugar 无法翻译的运算符，先按可翻译部分取回数据行、
  自动加载运算引用的导航（相当于隐式 `Include`，路径由 lambda 里的导航成员自动推导），
  再把源子树替换为已物化结果，由 LINQ-to-Objects 求值剩余部分（`SqlSugarClientSideEvaluator`）。
- **导航加载**：`SqlSugarIncludeLoader` 按 include 路径逐层用 `IN` 批查子实体，再按外键分组挂载到导航属性；同时应用子实体自身的全局过滤器（`IgnoreQueryFilters` 时一并关闭）。采用“批查 + 分组挂载”而非 SqlSugar 的一对多 Expression 重载——后者在自引用树下会按属性名配错关联字段（该结论来自本项目前序的 SqlSugar 一致性调研）。隐式 Include 的导航收集覆盖整个尾表达式的节点类型（含条件表达式、匿名/成员初始化投影、`is`/类型判定、调用等）——曾因收集器 `switch` 缺少这些分支而漏收集导航（表现为回退后导航未加载、投影得到 null），已修复并由 `SqlSugarPushdownGateFallbackTests` 锁住。引用导航（`IsOnDependent`）与集合导航的外键方向相反，已分开处理。
- **值生成**：`SqlSugarValueGeneratorSelector` 补齐整型“存储生成”主键的临时值生成器（对应 `EFCore.Relational` 的 `RelationalValueGeneratorSelector`）。
- **全局查询过滤器**：读取根实体的 `GetDeclaredQueryFilters()`，作为隐式 `Where` 拼在用户条件之前（官方文档：[Global Query Filters](https://learn.microsoft.com/en-us/ef/core/querying/filters)）；链上出现 `IgnoreQueryFilters()` 则全部跳过，`IgnoreQueryFilters(names)` 只跳过同名具名过滤器（匿名过滤器不受影响，与 EF 的 `GetApplicableQueryFilters` 一致）。
  额外做了一处 Provider 侧适配：过滤器常闭包捕获 `DbContext` 实例，而 EF 模型是按类型缓存的，首个实例会被“钉住”；`ContextRebindingVisitor` 把捕获的 `DbContext` 重绑到当前实例，使官方推荐的“过滤器引用上下文属性（如租户）”能随当前上下文生效。

### 左连接（LEFT JOIN）下推（设计要点）

`join … into … DefaultIfEmpty()` 在**支持的形状**下已下推为 `LeftJoin<T>`（其余回退，结果与 EF 一致）。关键点：

1. **元素别名 = 外层别名**（`ElementAliasIndex = 0`）；
2. 后续子句用**嵌套透明标识符**（C# 编译器生成的**匿名类型**）引用外层/内层实体 → 按**类型**把成员链替换为别名参数（`SqlSugarQueryStep.EntityAliases`）；结果选择器的两个参数用 `CapturedAliases`；
3. 内侧源的 `Where` 与内侧实体的**全局过滤器必须并入 ON**（放 WHERE 会把 LEFT JOIN 退化成 INNER）；
4. `Walk(内侧源)` 会覆盖 `plan.ElementType` 并混入内侧过滤器 → 必须 save/restore；
5. `TypedLambda` 的“按类型替换”必须在**主参数重绑之前**，且常量折叠要传**全部别名参数**（否则引用非 target 别名的子树如 `t1 != null` 会被误折叠）；
6. **允许投影前的 `Where`/`OrderBy`（作用在透明标识符上，按位置区分：`Select` **之前**的匿名类型参数是透明标识符，**之后**的才是投影结果）；投影**之后**的过滤/排序仅在“反融合／安全交换”支持的形状（非判空谓词）下推——见《投影后再过滤/排序》与《连接（JOIN）形状细目》，其余（含再次投影、判空谓词）不下推；
7. **闸门**：外层/内层为**同一实体类型**（无法按类型区分别名）→ 整链回退。**实体判空已支持**：`where b != null` 改写为主键判空（`b.Key IS (NOT) NULL`）后下推——否则 SqlSugar 会把实体与 null 的比较折叠成常量（`WHERE (@Const0)`）导致静默丢行。

验证：`左连接_已下推为LEFT_JOIN`（单条 SELECT + LEFT JOIN）、`左连接_投影前带过滤与排序_已下推`（列谓词+排序）、`左连接_投影前带实体判空_已下推`（`IS NOT NULL`）、`SqlSugarLeftJoinTests`、`SqlSugarFilterShapeMatrixTests`。

### 内连接（INNER JOIN）下推（设计要点）

`Queryable.Join(inner, outerKey, innerKey, resultSelector)`（= `join … on … equals … select`）在**支持的形状**下已下推为 `InnerJoin<T>`（其余回退，结果与 EF 一致）。关键点：

1. **结果选择器即投影**：`Join` 的两个参数分别（外层/内层）用 `CapturedAliases` 绑到别名，作为 `Select` 步骤；结果选择器直接返回某一侧实体时不追加投影、只设元素别名；
2. 内侧源的 `Where` 与内侧实体的**全局过滤器并入 ON**；
3. `Walk(内侧源)` 覆盖 `plan.ElementType` 并混入内侧过滤器 → save/restore；
4. **闸门**：`Join` 上方的步骤只允许 `Where`/`OrderBy`（**投影被编译器融合进结果选择器** → 需“反融合”）；两侧键为**单列成员访问或复合（匿名类型）键**；**链式／嵌套 `Join` 已支持**（左深链，各来源为实体根 + Where）；**投影后再过滤/排序已支持**（反融合；谓词含 null 比较时回退）。不满足则整条链回退客户端求值（两侧源各自物化后用 LINQ-to-Objects 连接，**不是数据库 JOIN**）。逐形状落点见《连接（JOIN）形状细目》（**该表为 join 形状的唯一事实来源**）。

验证：`内连接_已下推为INNER_JOIN`（单条 SELECT + JOIN）、`SqlSugarInnerJoinTests`（结果正确、投影到实体侧、投影后再过滤回退、内侧带过滤并入 ON）。

### 分组连接（GroupJoin）下推（设计要点）

`Queryable.GroupJoin(outer, inner, ok, ik, (o, g) => ...)` 在**分组只被聚合消费**时已下推为**相关标量子查询**（单条 SELECT）。做法（`SqlSugarGroupJoinRewriter`）：把整条表达式改写为**对`外层源`的 `Select`**，并把 `g.Count()` / `g.Any()`（可带谓词）替换为 `SqlFunc.Subqueryable<TInner>().AS(内层表名).Where(sub => sub.内键 == o.外键 [&& pred]).Count()/Any()`，再交给常规管线（单源投影 + 子查询）下推（**内层表名经 `AS` 显式指定**，绕开全局缓存，使同一实体在不同 DbContext 映射不同前缀表名时子查询也取当前上下文的表名）。关键点：

1. **必须在别名/参数处理之前**（在 `BuildPlan` 入口）改写；
2. 内键/外键为**单列成员访问**或**复合（匿名类型）键**（两侧按位置配对拼 ON）；
3. 内侧源的 `Where`（列谓词）**并入子查询**；谓词含**导航访问**时不改写；
4. **闸门**：分组被**当集合使用**（`g` 被直接引用 / `g.Select` / `g.ToList` 等）、内侧源带 `Select`/其它步骤 → 不改写，整链回退客户端求值（**结果与 EF 一致**：实测 EF 用 1 条 JOIN 查询 + 内存分组，我们 2 条 SELECT + 内存分组，仅多一次往返）。
5. 内层实体的**全局过滤器**同样**并入子查询**（子查询不自动携带 EF 过滤器，不并会计数偏大）；内侧链上的 `IgnoreQueryFilters`（全关/具名）按 EF 语义生效（具名只关同名，匿名过滤器仍生效）。

验证：`GroupJoin_分组被聚合消费_已下推为标量子查询`、`GroupJoin_Any谓词_已下推`、`GroupJoin_分组当集合使用_回退且结果正确`、`GroupJoin_内侧带过滤_并入子查询_已下推`。

### 投影后再过滤/排序：安全交换（设计要点）

`Select(投影).Where(谓词)` / `...OrderBy(键)` 在 **可翻译子集**下已交换为 `Where(谓词∘投影).OrderBy(键∘投影).Select(投影)` 并下推为单条 SQL（`SqlSugarProjectionCommuter`，在 `BuildPlan` 入口执行）。关键点：

1. **白名单闸门**：投影体与后置算子的 lambda 只能是 参数/常量/成员访问/转换/二元运算/取反 + 字符串与 `Math` 的白名单方法；出现其它调用（本地方法、LINQ 方法等）即**不改写**（保持回退，结果仍正确）；
2. 只允许 `Where`/`OrderBy`/`OrderByDescending`/`ThenBy`/`ThenByDescending` 在投影之上；`Skip/Take/Distinct/再次投影` 一律不改写；
3. 交换后仍会检查是否残留“投影后再过滤/排序”（嵌套形态）→ 若残留则放弃改写。

验证：`投影之后再过滤_已下推`（单条 SELECT 且含 WHERE）、`投影之后再过滤_匿名投影_已下推`（匿名投影）、`投影之后再过滤_含非白名单调用_回退且结果正确`（不改写、无 WHERE）、`投影之后再过滤_安全交换下推且结果正确`。

### 连接（JOIN）形状细目（**实测**）

> 把“join 相关”逐个形状列清楚（下推成什么 SQL / 是否回退），避免“笼统说支持 Join”导致误判。每行都有用例或代码闸门依据。

| 形状                                                                                                             | 落点（SQL）                                               | 状态                                                                                                                                                                                                                                   | 依据                                                                              |
| ---------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------- |
| `SelectMany(x => x.Nav)`（集合导航）                                                                             | `INNER JOIN`                                              | ✅ 下推                                                                                                                                                                                                                                | `集合展开后取自身列_下推为INNER_JOIN`                                             |
| `SelectMany` 多跳（中间过**引用导航**（必需或可选），如 `ur.Role.RolePermissions`、`p.OptItem.SubItems`）        | 多级 `INNER JOIN`                                         | ✅ 下推                                                                                                                                                                                                                                | `多跳集合选择器_下推为多级INNER_JOIN`、`可选中间引用导航_展开_与EF一致`           |
| 集合选择器内再投影（`Nav.Where(pred).Select(proj)`）                                                             | `JOIN` + 投影                                             | ✅ 下推                                                                                                                                                                                                                                | `集合选择器内再投影_下推为JOIN加投影`                                             |
| 展开后访问引用导航（`SelectMany(...).Select(ur => ur.Role.X)`）                                                  | 额外 `INNER JOIN`                                         | ✅ 下推                                                                                                                                                                                                                                | `展开后访问引用导航_已下推为JOIN`                                                 |
| `Queryable.Join(...)`（内连接，键为**单列**成员）                                                                | `INNER JOIN`                                              | ✅ 下推                                                                                                                                                                                                                                | `内连接_已下推为INNER_JOIN`                                                       |
| 左连接（`join…into…DefaultIfEmpty()`）                                                                           | `LEFT JOIN`                                               | ✅ 下推                                                                                                                                                                                                                                | `左连接_已下推为LEFT_JOIN`                                                        |
| 左连接 + 投影前 `Where`（**列谓词**）/`OrderBy`                                                                  | `LEFT JOIN`（单条 SELECT）                                | ✅ 下推                                                                                                                                                                                                                                | `左连接_投影前带过滤与排序_已下推`                                                |
| 左连接 + `where b != null`（实体判空）                                                                           | `LEFT JOIN` + `b.Key IS NOT NULL`                         | ✅ 下推（Provider 改写实体判空→主键判空）                                                                                                                                                                                              | `左连接_投影前带实体判空_已下推`                                                  |
| `GroupJoin`（`into g` 分组形态，不接 `DefaultIfEmpty`），分组**只被聚合消费**（`g.Count()`/`g.Any()`，可带谓词） | 相关标量子查询（单条 SELECT）                             | ✅ 下推（重写为外层 `Select` + `SqlFunc.Subqueryable<T>().Where(...).Count()/Any()`）                                                                                                                                                  | `GroupJoin_分组被聚合消费_已下推为标量子查询`、`GroupJoin_Any谓词_已下推`         |
| `GroupJoin`：分组被**当集合使用**（`g.Select(...)`/`g.ToList()` 等）                                             | 2 条 SELECT + 内存分组（EF 为 1 条 JOIN 查询 + 内存分组） | ⚠️ 回退（**结果与 EF 一致**，但多一次往返）。**当前实现路径无法单查询物化该形状（已实测）**：需把 JOIN 行投影成 pair（两实体），但 SqlSugar 只能物化**匿名类型**（运行期无法构造），`ValueTuple`/`Tuple` 实测抛 `InvalidCastException` | `GroupJoin_分组物化为集合_与EF一致`、`GroupJoin_分组当集合使用_回退且结果正确`    |
| `GroupJoin`：**内侧源带 Where**（列谓词，并入子查询）                                                            | 相关标量子查询（单条 SELECT）                             | ✅ 下推                                                                                                                                                                                                                                | `GroupJoin_内侧带过滤_并入子查询_已下推`                                          |
| `GroupJoin`：内层实体带**全局过滤器**（并入子查询）                                                              | 相关标量子查询（单条 SELECT）                             | ✅ 下推                                                                                                                                                                                                                                | `GroupJoin_内层带全局过滤器_并入子查询_已下推`                                    |
| `GroupJoin`：内侧链带 **IgnoreQueryFilters**（全关/具名）                                                        | 相关标量子查询（单条 SELECT）                             | ✅ 下推                                                                                                                                                                                                                                | `GroupJoin_内侧忽略过滤器_并入子查询_已下推`                                      |
| `GroupJoin`：内侧源带 **Select/其它步骤**                                                                        | —                                                         | ⚠️ 回退                                                                                                                                                                                                                                | `SqlSugarGroupJoinRewriter` 闸门                                                  |
| 左连接 投影后再过滤/排序（非判空谓词；投影被编译器**融合**进结果选择器）                                         | `LEFT JOIN`（单条 SELECT）                                | ✅ 下推（“反融合”改写）                                                                                                                                                                                                                | `左连接_投影后过滤_非判空谓词_已下推`                                             |
| 左连接 投影后再过滤（谓词含“计算表达式与 null 比较”）                                                            | 2 条 SELECT + LINQ-to-Objects 连接                        | ⚠️ 回退（SqlSugar 把 null 常量绑成字符串 'NULL'）                                                                                                                                                                                      | `左连接_投影后再过滤_含判空_回退但结果正确`                                       |
| **内连接** 投影后再过滤/排序（非判空谓词）                                                                       | `INNER JOIN`（单条 SELECT）                               | ✅ 下推（同样“反融合”）                                                                                                                                                                                                                | `内连接_投影后再过滤排序_已下推`                                                  |
| 内连接 投影后再过滤（谓词含“计算表达式与 null 比较”）                                                            | 2 条 SELECT + LINQ-to-Objects 连接                        | ⚠️ 回退（**结果与 EF 一致**）                                                                                                                                                                                                          | `内连接_投影之后再过滤_回退且结果正确`、`回退与边界形状_与EF对照`                 |
| `Join`：**多列（复合）键**                                                                                       | `INNER JOIN`（多列 ON）                                   | ✅ 下推                                                                                                                                                                                                                                | `内连接_复合键_已下推`                                                            |
| 左连接：**多列（复合）键**                                                                                       | `LEFT JOIN`（多列 ON）                                    | ✅ 下推                                                                                                                                                                                                                                | `左连接_复合键_已下推`                                                            |
| 内连接：**同类型自连接**（同一张表 Join 两次）                                                                   | `INNER JOIN`（单条 SELECT）                               | ✅ 下推（键/投影靠参数位置区分）                                                                                                                                                                                                       | `内连接_同类型自连接_已下推`                                                      |
| 左连接：**外层/内层同一实体类型**                                                                                | 2 条 SELECT + LINQ-to-Objects 连接                        | ⚠️ 回退（**结果与 EF 一致**）                                                                                                                                                                                                          | `回退与边界形状_与EF对照`（闸门：`TryUseLeftJoinPushdown`）                       |
| **嵌套 `Join`**（链式：`from a join b join c`）                                                                  | `INNER JOIN`（多级）                                      | ✅ 下推                                                                                                                                                                                                                                | `内连接_链式Join_已下推`                                                          |
| `SelectMany` 选择器：**自引用 / 重复表**（同一张表 ≤ 2 次，SqlSugar 自动别名）                                   | `INNER JOIN`                                              | ✅ 下推                                                                                                                                                                                                                                | `自引用展开_与EF一致`                                                             |
| `SelectMany` 选择器：**影子外键**                                                                                | —                                                         | ❌ **抛 `NotSupportedException`**（**不是“回退且结果正确”**；JOIN 闸门不放行的同时，客户端兜底的隐式 Include 仍需按影子键加载子实体 → 整体报错。需在模型上显式配外键）                                                                 | `影子外键_SelectMany_明确报NotSupportedException`、`SqlSugarJoinPlanBuilder` 闸门 |

> **回退语义**：主源与内侧源各自物化后用 **LINQ-to-Objects 连接**（**不是数据库 JOIN**），代价是多条 SELECT。**已登记结果断言（结果与 EFCore.Sqlite 一致）**的回退形状：`GroupJoin` 分组当集合（`GroupJoin_分组物化为集合_与EF一致`、`GroupJoin_分组当集合使用_回退且结果正确`）、左连接/内连接 投影后含判空谓词（`左连接_投影后再过滤_含判空_回退但结果正确`、`内连接_投影之后再过滤_回退且结果正确`）、内连接 投影后含判空（`回退与边界形状_与EF对照`）、投影后再过滤非白名单（`投影之后再过滤_含非白名单调用_回退且结果正确`）。**不保证结果正确的形状（明确报错，不是“回退”）**：`SelectMany` 选择器**影子外键** → 抛 `NotSupportedException`（`影子外键_SelectMany_明确报NotSupportedException`）。（`GroupJoin` 内侧源带 `Select` 已补 `GroupJoin_内侧源带Select_回退且结果正确`。）

## 测试与验收

### 运行

> 测试与行为基准统一用 SQLite（`EFCore.Sqlite` 是唯一基准），这不代表推荐用 SQLite 承载目标场景；换方言只需换 `DbType`。

```sh
# 以下命令均从仓库根目录执行
dotnet build SqlSugar.EntityFrameworkCore.slnx                    # 编译（0 警 0 错）
dotnet test                                                       # 全部用例：自建 288 + 官方 3
```

**端到端（可选）**：宿主仓 `wta9` 的 `backend/tests/Wta.Tests` 可用 `WTA_TEST_DB_PROVIDER=sqlsugar-sqlite` 把整批集成测试切到本 Provider；一键双跑脚本为宿主仓 `backend/tools/run-backend-integration.ps1`（需宿主引用本包或本地包源）。

测试链：自建测试为 **xunit v3 + Microsoft.Testing.Platform**；官方 Specification Tests 包基于 xunit 2.x，用 `YTest.MTP.XUnit2` 适配到 MTP。两者都由根 `global.json` 的 `test.runner` 统一驱动，在仓库根直接 `dotnet test` 即可。

### 验证结果（实测）

- 自建测试 **288** + 官方 Specification Tests **3**，全绿；解 0 警 0 错。
- 拆仓前用宿主仓 `wta9` 的 `backend/tests/Wta.Tests` 在 `sqlite` 与 `sqlsugar-sqlite` 下双跑，均 **292/292 通过**（脚本 `backend/tools/run-backend-integration.ps1`）。
- 示例查询经实测生成：

```sql
SELECT `Id` AS `Id` , `Name` AS `Name` FROM `User` WHERE ( `Name` = 'Tom' ) ORDER BY `Id` ASC
```

### 官方 Specification Tests

基于 `Microsoft.EntityFrameworkCore.Specification.Tests`，自建 `SqlSugarTestStore`（每个 store 一个 SQLite 文件，建表走 `EnsureCreated`）与 `SqlSugarTestStoreFactory`，其余沿用官方基座；默认运行 `CompositeKeyEndToEndTestBase`（3 用例）。

接入官方测试后立刻暴露并修复了两个真问题（已体现在代码里）：

1. `ITypeMappingSource` 必须注册为 **Singleton**——官方测试用 `UseInternalServiceProvider` 开启作用域校验，我们原来写成 Scoped，会报 “Cannot consume scoped service … from singleton 'IMemberClassifier'”。
2. **复合主键下的自增映射过宽**——原来把所有整型 `ValueGenerated.OnAdd` 列都当自增列，导致“非单列主键的生成列”被 SqlSugar 跳过而触发 NOT NULL；现收窄为“仅单列整型主键”，并在 `SqlSugarValueGeneratorSelector` 中对其他生成数值列改为客户端产生真实值（因为写入路径不回读任意存储生成列；`RelationalValueGeneratorSelector` 的做法是给临时值等待回填）。

**未接入的基类与阻塞点**（`*.cs.off` 保留文件）：`GraphUpdatesTestBase` / `StoreGeneratedTestBase` / `FieldMappingTestBase` 的模型大量使用当前不支持的建表/映射特性，fixture 初始化（`EnsureCreated`）即失败；`ComplianceTestBase` 是“必须实现全部官方基类”的元测试，不能部分接入；`AdHoc*QueryTestBase` 能跑但实测 59 例中 44 挂（实体继承/判别列、影子属性、`EF.CompileQuery`、枚举转换等）。根因是 SqlSugar 的模型约束：

- **非 public 构造函数（决定性）**：SqlSugar 运行时校验 `typeof(T).GetConstructors().Length == 0`，实体 API 还要求 `where T : class, new()`。
- **field-only 映射**：EF 属性只有 `FieldInfo` 时 SqlSugar 建不出列（`No columns found`）。
- **异型主键**：如 `BoolOnlyKey<T>` 生成的 DDL 片段 SQLite 无法解析。

结论：适用范围为“有 public 无参构造函数的实体”；要覆盖这些基类只能绕过 SqlSugar 查询管线（依赖其内部对象图，属脆弱改造），已列入《已搁置》。扩展过程另反哺了一个修复：值转换后的主键（如 `int`→`string`）不再被当作自增列。

### 接入真实项目时反哺的修复（已落地并有回归测试）

1. **EF 未映射的 CLR 属性被当成列**：`[NotMapped]` / `Ignore()` 的属性会被 SqlSugar CodeFirst 建列 → 插入报 `NOT NULL constraint failed`；现已忽略。
2. **插入时实体 CLR 值与 EF 当前值分叉**：父实体插入拿到自增主键后 EF 已更新子实体外键当前值，但 CLR 属性仍是 0 → 子表外键**静默落库为 0**；现插入前把 EF 当前值同步回实体，并由 `UpdateEntryOrderer` 按外键依赖排序（父先子后）。
3. **投影到无无参构造的类型**（如 `record TenantInfo(Guid Id, string Number)`）：SqlSugar 物化器只会 `newobj` 无参构造，抛 `ArgumentNullException(Parameter 'con')`；现对这类投影回退客户端求值（匿名类型与标量投影不受影响）。
4. **空 `Guid` 主键被改写成随机 Guid**：SqlSugar `InsertableHelper._ExecuteCommand` 会把空 Guid 主键改成 `Guid.NewGuid()`，与 `ValueGeneratedNever()` 的显式 `Guid.Empty` 冲突；现插入后把这类主键修正回 `Guid.Empty`（实体与数据库行都改）。

## 能力与限制矩阵

### EF Core 用户可见契约：能力矩阵（**实测**）

> 口径：按 **EF Core 对外契约**（不是“SqlSugar 能不能翻”）逐项实测。下表的每一项都有用例或探针依据；未实测的写“未验证”。

**DbSet / ChangeTracker 契约**

| 契约                                                                           | 状态   | 缺口   | 依据                                     |
| ------------------------------------------------------------------------------ | ------ | ------ | ---------------------------------------- |
| `Add`/`AddRange`/`Update`/`UpdateRange`/`Remove`/`RemoveRange` + `SaveChanges` | ✅     | —      | SqlSugarSaveChangesTests                 |
| `Find(id)` / `FindAsync(id)`                                                   | ✅     | —      | 实测（先查跟踪器再访库，语义与 EF 一致） |
| `Attach(entity)` + `Entry(e).State = Modified`                                 | ✅     | —      | 实测 affected=1                          |
| `Entry(e).Property(x => x.Name).IsModified = true`                             | ✅     | —      | 实测 affected=1（只写该列）              |
| `ChangeTracker.Clear()` / `Entry(e).State`                                     | ✅     | —      | SqlSugarDatabaseFacadeTests              |
| `CurrentValues`/`OriginalValues`/`GetDatabaseValues`                           | 未验证 | 待评估 | 并发冲突场景会用，待核实                 |

**Queryable 运算符**

| 类别                | 能力                                                                                                                        | 状态                                                                               | 缺口                                                                                                       |
| ------------------- | --------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------- |
| 过滤/投影/排序/分页 | `Where` `Select` `OrderBy`/`ThenBy` `Skip` `Take`                                                                           | ✅                                                                                 | —                                                                                                          |
| 去重                | `Distinct`                                                                                                                  | ✅                                                                                 | —                                                                                                          |
| 类型                | `Cast<T>`（向上转型／根类型冗余）                                                                                           | ✅ 已支持                                                                          | —                                                                                                          |
| 类型                | `Cast<T>`（依赖实体继承的形状）                                                                                             | ❌                                                                                 | A（前置：继承，与 `OfType`／实体继承同类；**仅 EF 支持的形状计缺口**，EF 亦不支持的不计）                  |
| 类型                | `OfType<T>`（**根类型**）                                                                                                   | ✅ 恒等                                                                            | —                                                                                                          |
| 类型                | `OfType<T>`（下钻**派生类型**）                                                                                             | ❌                                                                                 | A（需 TPH 判别列；判别列为影子属性、无法映射/逐行物化；抽象基类被 SqlSugar `where T : class, new()` 拒绝） |
| 集合运算            | `Union` `Concat`                                                                                                            | ✅ 下推为 `UNION` / `UNION ALL`（含链式展平 + 上方 `Where`/`OrderBy`/`Select`）    | —                                                                                                          |
| 集合运算            | `Intersect` `Except`                                                                                                        | ❌                                                                                 | A（SqlSugar 无原生支持，需 EXISTS/NOT EXISTS emulation）                                                   |
| 连接                | `Join`（内连接 `join … on … equals … select`）                                                                              | ✅ 支持形状下推为 `INNER JOIN`；其余回退                                           | B（仅未下推形状）                                                                                          |
| 连接                | `GroupJoin`                                                                                                                 | ✅ 分组只被聚合消费时下推为相关标量子查询；其余回退                                | B（仅未下推形状）                                                                                          |
| 连接                | 左连接 `join … into … DefaultIfEmpty()`                                                                                     | ✅ 支持形状下推为 `LEFT JOIN`；其余回退                                            | B（仅未下推形状）                                                                                          |
| 展开                | `SelectMany`（导航 / 多跳 / 选择器内投影）                                                                                  | ✅ 下推为 JOIN                                                                     | B（仅不可下推形状）                                                                                        |
| 展开                | 非导航 `SelectMany(x => 另一查询)`                                                                                          | ⚠️ 客户端求值（**结果正确**；EF 走 `CROSS JOIN`/`JOIN`）                           | B（仅未下推）                                                                                              |
| 分组                | `GroupBy` + 聚合 / `g.Any` / `HAVING`                                                                                       | ✅ 下推为 `GROUP BY`                                                               | —                                                                                                          |
| 序列                | `DefaultIfEmpty()`（独立形状）                                                                                              | ✅ 客户端求值（空集→补一行默认值，与 EF 一致；EF 走 SQL）                          | B（仅未下推）                                                                                              |
| 序列                | `Reverse`（有 `OrderBy`）                                                                                                   | ✅ 翻转已有排序方向                                                                | —                                                                                                          |
| 序列                | `Reverse`（无排序）                                                                                                         | ❌                                                                                 | —（**无排序时 EF 亦报错** → 非缺口；我们同样抛明确异常）                                                   |
| 序列                | `SequenceEqual`                                                                                                             | ❌                                                                                 | —（**EF 也不支持** → 非缺口，见 `EF基准_A层形状支持情况`）                                                 |
| 终止                | `First` `FirstOrDefault` `Single` `SingleOrDefault` `Count` `LongCount` `Any` `All` `ElementAt` `Sum` `Min` `Max` `Average` | ✅                                                                                 | —                                                                                                          |
| 终止                | `Queryable.Contains(item)`                                                                                                  | ✅ **实体**形状下推为单条 SQL（按主键 `WHERE` + `Any`）；**标量投影**仍客户端兜底  | B（仅标量投影未下推）                                                                                      |
| 终止                | `Last` / `LastOrDefault`                                                                                                    | ✅                                                                                 | —                                                                                                          |
| 子查询              | 谓词内 `Any` / `All`                                                                                                        | ✅ 重写为 EXISTS / NOT EXISTS                                                      | —                                                                                                          |
| 子查询              | 谓词内 `Contains(可查询)`（单成员投影；源可为内联链/**常量**/**闭包成员**）                                                 | ✅ 重写为 EXISTS                                                                   | —（多成员/`Contains(实体)` **EF 亦不支持 → 非缺口**）                                                      |
| 投影后再过滤/排序   | `Select(...).Where/OrderBy(...)`                                                                                            | ✅ 可翻译子集下“安全交换”后下推；其余回退                                          | B（仅未下推形状）                                                                                          |
| 异步                | `ToListAsync` 等                                                                                                            | ✅                                                                                 | —                                                                                                          |
| 异步                | `AsAsyncEnumerable`                                                                                                         | ⚠️ 先物化再产出（非真流式）——真流式**试过并已放弃**（实测两个缺陷，见已知限制 #4） | C（行为说明）                                                                                              |
| 编译查询            | `EF.CompileQuery` / `CompileAsyncQuery`                                                                                     | ❌ **明确报 `NotSupportedException`**（不支持）                                    | A                                                                                                          |

**导航**

| 能力                                                                  | 状态                                                                                                                                                                                                                  | 缺口      |
| --------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | --------- |
| `Include` / `ThenInclude`（普通导航）                                 | ✅                                                                                                                                                                                                                    | —         |
| 跳过导航 / 多对多（`Skip Navigation`）                                | ❌**建表即失败**（SqlSugar 无法为 EF 的共享类型联接表建表：其 CLR 类型是 `Dictionary<string,object>`，报 `Dictionary`2 创建失败`）；EF 支持（`SelectMany`/`Include`）；backend 用**显式连接实体**建模多对多，不受影响 | A         |
| 显式加载 `Entry(e).Reference(...).Load()` / `.Collection(...).Load()` | ✅（EF 的 `Load` 走查询管线 → 本 Provider 接管）                                                                                                                                                                      | —         |
| Lazy Loading（`UseLazyLoadingProxies`）                               | ❌ 未注册代理                                                                                                                                                                                                         | C（不做） |

**模型 / 关系**

| 能力                                                                                       | 状态                                                                                                                                                              | 缺口   |
| ------------------------------------------------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------ |
| 表/列名、可空性、长度、`HasColumnType`、精度（`HasPrecision`）、索引、必填、值生成、值转换 | ✅                                                                                                                                                                | —      |
| 关系（`HasOne`/`HasMany`/`WithOne`/`WithMany`/`HasForeignKey`）                            | ✅ 运行时用于 Include/导航下推                                                                                                                                    | —      |
| 关系外键**约束落库**（DDL 的 `FOREIGN KEY` / `ON DELETE CASCADE`）                         | ✅ **Provider 补齐**（SqlSugar CodeFirst 不生成 → 建表后按 EF 模型注入；SQLite 不支持给已建表补 FK，故对**空表**用原 DDL 重建；并开 `foreign_keys` 强制）         | —      |
| 复合外键 / `HasPrincipalKey` / `AlternateKey`                                              | ⚠️ 复合键单列可用；多列外键在下推中回退                                                                                                                           | B      |
| 影子外键/影子键                                                                            | ❌ 明确报错（需显式配外键；`影子外键_SelectMany_明确报NotSupportedException`）                                                                                    | A      |
| JSON 列（`OwnsOne`/`OwnsMany` + `ToJson`）                                                 | ❌ **明确报错**（SqlSugar 不识别：会把 owned 类型当**独立表**建、主表无 JSON 列、读回默认值即**静默错误**，故 Provider 显式拒绝；EF 支持）                        | A      |
| Keyless Entity（`HasNoKey`）                                                               | 未验证                                                                                                                                                            | 待评估 |
| 实体继承（TPH/TPT/TPC、discriminator）                                                     | ⚠️ 模型**可含**继承（官方 CompositeKey 模型即有继承且通过）；**依赖判别列**的能力（`OfType` 下钻、多态物化）❌；抽象基类被 SqlSugar `where T : class, new()` 拒绝 | A      |

**Database API 边界**

| API                                                                     | 状态 | 缺口                                                                                                                                                                                                                |
| ----------------------------------------------------------------------- | ---- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `EnsureCreated` / `EnsureDeleted` / `BeginTransaction` / `ProviderName` | ✅   | —                                                                                                                                                                                                                   |
| `Migrate` / `MigrateAsync`                                              | ❌   | **C（明确不做）**：产品范围决策——建表统一走 `EnsureCreated`，用户已确认不做数据迁移                                                                                                                                 |
| `GetConnectionString` / `GetDbConnection` / `GenerateCreateScript`      | ✅   | —（Provider 注册 `IRelationalConnection`（连接）与 `IRelationalDatabaseCreator`（建表脚本，复用 SqlSugar CodeFirst 列映射与 DDL 模板 + 补索引）；实测 `关系型FacadeAPI_连接与建脚本均可用`）                        |
| `Database.ExecuteSqlRaw` / `ExecuteSqlInterpolated` / `DbSet.FromSql*`  | ✅   | —（`ExecuteSqlRaw*` 经自定义 `SqlSugarRawSqlCommandBuilder`/`SqlSugarRelationalCommand` 交给 SqlSugar `Ado`；`FromSql*` 从原始 SQL 物化源、后续步骤客户端求值；实测 `SqlSugarRawSqlTests`、`SqlSugarFromSqlTests`） |

### 表达式兼容矩阵（**实测**）

> 谓词/投影内**表达式节点与 CLR 方法**的覆盖情况（与“Queryable 运算符”是两回事）。每项都有实测依据。

| 类别      | 表达式                                                                                           | 状态                                                               | 缺口 |
| --------- | ------------------------------------------------------------------------------------------------ | ------------------------------------------------------------------ | ---- |
| 字符串    | `StartsWith` / `EndsWith` / `Contains(字符串)` / `Replace` / `Substring` / `ToLower` / `ToUpper` | ✅                                                                 | —    |
| 字符串    | `IndexOf(字符串)`                                                                                | ✅（Provider 改写为 `SqlFunc.CharIndexNew(...) - 1` 对齐 0-based） | —    |
| 字符串    | `string.Equals(x, y)`                                                                            | ✅                                                                 | —    |
| 字符串    | `x.Trim().Length`（嵌套调用）                                                                    | ✅                                                                 | —    |
| 空值      | `== null` / `!= null` / `??` / `HasValue` / `.Value`                                             | ✅                                                                 | —    |
| 条件      | `? :` 条件表达式                                                                                 | ✅                                                                 | —    |
| 日期      | `Year` / `Month` / `Day`、`AddDays`、日期比较                                                    | ✅                                                                 | —    |
| 数学/数值 | `+ - * / %`、数值转换 `(long)`                                                                   | ✅                                                                 | —    |
| 数学/数值 | `Math.Abs(...)`                                                                                  | ✅                                                                 | —    |
| 枚举      | 枚举比较（`x.Status == Enum.Value`）                                                             | ✅                                                                 | —    |
| 集合      | 本地集合 `Contains`（→ `IN`）                                                                    | ✅                                                                 | —    |
| 投影      | 匿名类型复合投影                                                                                 | ✅                                                                 | —    |
| 元数据    | `EF.Property<T>(e, "Name")` → 改写为成员访问                                                     | ✅                                                                 | —    |

> 实现方式：`SqlSugarFunctionRewriter` 把 SqlSugar 不认识/写错的 CLR 调用改写为等价 `SqlFunc.*`（`Math.Abs(x)` → `SqlFunc.Abs(x)`；`string.Trim()` → `SqlFunc.Trim(x)`；`string.Length` → `SqlFunc.Length(x)`；`string.IndexOf(y)` → `SqlFunc.CharIndexNew(x, y) - 1`——SqlSugar 原生把 `IndexOf` 翻成 `INSTR`（1-based）却**漏减 1**，会差一位），与 `EfPropertyRewriter` 同层执行。

### 与 EFCore.Sqlite 的行为对照（**实测**）

> 基准：本文把 `EFCore.Sqlite` 定为行为基准。下表为**同一份 SQLite 数据、同一查询形状**，两边分别执行后比对的结果（用例：`SqlSugarEfSqliteParityTests`）。

| 形状                                                                        | EF (Sqlite)                                      | 我们                   | 结论                       |
| --------------------------------------------------------------------------- | ------------------------------------------------ | ---------------------- | -------------------------- |
| 多级链 `SelectMany().SelectMany()`（下推多级 JOIN）                         | `[1,2,3]`                                        | `[1,2,3]`              | ✅ 一致                    |
| 可选中间引用导航 `SelectMany(p => p.OptItem.SubItems)`（下推为 INNER JOIN） | `[1,2,3]`                                        | `[1,2,3]`              | ✅ 一致                    |
| 投影后再过滤（客户端兜底）                                                  | `[p1,p3]`                                        | `[p1,p3]`              | ✅ 一致                    |
| 左连接（下推 `LEFT JOIN`）                                                  | `[1:1,1:2,2:3,3:null]`                           | `[1:1,1:2,2:3,3:null]` | ✅ 一致                    |
| 选择器内再投影                                                              | ❌ `requires SQL APPLY, not supported on SQLite` | 可运行                 | 我们**更宽松**（非不一致） |
| 多跳集合选择器（引用+集合）                                                 | ❌ 同上                                          | 可运行                 | 同上                       |

**已发现的真实分歧（列入 A 层待修）**：查询内**字符串插值/拼接 + 条件表达式**的组合与 EF 不一致——如 `$"{p.Id}:{(item == null ? "null" : item.Id.ToString())}"`：EF 输出 `3:null`，我们输出 `3:`（条件分支被错误渲染）。

### 已知限制（后续阶段）

本节是“当前精简实现 ↔ 完善 Provider 目标”的差距清单，不是产品边界承诺。

1. 写入已支持 `SaveChanges` 的 Add/Update/Delete（含只写修改列、自增回填、并发令牌）与查询级批量写入 `ExecuteDelete` / `ExecuteUpdate`（支持 `IgnoreQueryFilters`）；自动事务已对齐 `AutoTransactionBehavior`（`Never` 不开、`Always` 总是开、默认 `WhenNeeded` 多条变更时开；已有环境事务则不重复开）。**未支持**：`IRelationalConnection`（关系型连接 facade）、Provider 专有 `ExecutionStrategy`（沿用 EF 默认非重试策略）。
2. **连接 / 左连接 / 内连接 / 分组连接**：逐形状落点见《连接（JOIN）形状细目》（**该表为 join 形状的唯一事实来源**）。要点：**已下推**——`SelectMany`（集合导航 / 多跳（中间引用导航**必需或可选**）/ 选择器内投影 / 展开后引用导航 / **自引用·重复表（≤2 次）**）→ `INNER JOIN`；`Queryable.Join`（**单列与复合键**、含**链式／嵌套 Join**、**同类型自连接**、**投影后再过滤/排序（非判空）**）→ `INNER JOIN`；左连接（`join…into…DefaultIfEmpty()`，含**投影前列谓词/排序**、**实体判空** `where b != null`、**复合键**、**投影后再过滤/排序（非判空）**）→ `LEFT JOIN`；`GroupJoin`（分组**只被聚合消费**时）→ 相关标量子查询（单条 SELECT，内侧源的 `Where`／内层全局过滤器／`IgnoreQueryFilters` 并入子查询）。**回退客户端求值**——`GroupJoin` 的分组被**当集合使用**或内侧源带 `Select`/其它步骤、左连接／内连接的**投影后过滤/排序且谓词含“计算表达式与 null 比较”**、左连接的**外层内层为同一实体类型**、`SelectMany` 选择器**影子外键**（选择器自引用/重复表 **≤2 次已下推**，见细目表）。**尚未支持**：跳过导航（多对多）。`AsSplitQuery()` 作为**忽略标记**（只影响 SQL 拆分方式、结果集不变，故按单查询执行）。另：`GroupBy` 聚合投影服务端下推为 `GROUP BY`；无法下推的复杂形状回退客户端求值（见第 12 条）。
3. **投影之后的过滤/排序**：SqlSugar 直接处理 `Select(...).Where/OrderBy(...)` 会生成坏 SQL（实测 `SELECT Name FROM T WHERE ( 'x' )`，列引用丢失），故 Provider 把**可翻译子集**安全交换为**过滤/排序在前、投影在后**（`SqlSugarProjectionCommuter`；`Select(投影).Where(p)` → `Where(p∘投影).Select(投影)`，语义等价）→ 单条 SQL。**不改写（保持客户端回退，结果仍正确）**：投影或后置算子里出现**白名单之外的方法调用**（如本地方法、`ToUpperInvariant`）、或链上还套了 `Skip/Take/Distinct/再次投影`。**已支持**：**匿名类型 / 成员初始化**投影（内联后做“匿名成员折叠”：`new {{ u.Name }}.Name` → `u.Name`）。回退时代价是该链会（**单条**）取回源行后在内存完成投影/过滤/排序——即“扩大读取量”。注意：**命中该形状的链也不再下推**（如 `GroupBy(...).Select(...).OrderBy(...)` 仍由 GroupBy 路径处理排序）。基于同一原因（非实体列表达式），终结算子 `Queryable.Contains(...)` 的**标量投影**形状仍取回行后内存判断（默认相等性）；**实体**形状已**下推为单条 SQL**（按**主键** `WHERE` + `Any`，对齐 EF 的主键比较语义）。
   注意区分：**谓词里的集合 `Contains`**（如 `list.Contains(x.Prop)`、`numbers.Contains(EF.Property<string>(o, "Number"))`）**已支持**（翻译为 IN），与上面的终结算子不是同一回事。
4. **`AsAsyncEnumerable`：保持“先物化再产出”（**已放弃真流式**）**。曾试过用 SqlSugar `GetAsyncEnumerable` 真流式（含“仅无活动事务时启用”的条件方案），但**实测发现两个缺陷**，故**回退到先物化**（等价于 `ToListAsync` 语义，且嵌套查询安全）：
   **缺陷①：破坏进行中的事务**。`GetAsyncEnumerable`（auto-close 开时）结束会调 `Ado.Close()`，而 `AdoProvider.Close()` = **`Transaction = null`（丢弃事务引用）+ `Connection.Close()`** → 进行中的事务被丢弃/回滚。**4 组对照实验**（唯一变量 auto-close × 读法）：`ac+list=1`、**`ac+stream=0`**、`na+list=1`、**`na+stream=1`** → 唯一导致丢失的变量就是那次 `Close()`；`CommitTran` 不抛异常（静默丢弃，非显式提交/回滚）；同一 client（排除“查到另一连接”）。
   **缺陷②：枚举中再查询会 NRE**。真流式时连接/reader 被占着，**枚举过程中再发起查询** → 关闭（仍有活动 reader 的）连接 → `Microsoft.Data.Sqlite.SqliteConnection.Close()` 抛 `NullReferenceException`（实测栈）。而“循环里查库”很常见，不能因此变红。
   **为何没采用“`!client.Ado.IsAnyTran()` 条件流式”**：它只能规避缺陷①（`IsAnyTran()` = `Transaction != null`，源码上确实覆盖 Provider 的显式/自动事务），**不能规避缺陷②** —— 无事务时仍会 NRE。故真流式**整体放弃**。
   **测试（含特征化，作为 SqlSugar 升级时的“报警器”）**：`异步流枚举中再次查询_不报错`、`事务内_异步流读不丢写入`（提交后用全新连接确认持久化）、`SqlSugar缺陷特征化_事务内GetAsyncEnumerable丢写入_关掉AutoClose则不丢`、`SqlSugar缺陷特征化_流式枚举中再查询会NRE`。
   **长期方案（Phase 3，已定）**：**保持先物化**。“绕过 auto-close”不划算——要么全局关 auto-close（连接生命周期改由 Provider 接管，影响面大；且同一连接不能并发多 reader，嵌套查询仍不安全 ✗），要么改 SqlSugar 源码 ✗。收益（超大结果集的内存）与风险/复杂度不成比例。**重评条件**：SqlSugar 提供“不关连接／可配置关闭”的流式 API，或底层支持同连接多 reader 时再评估。
5. 表名/列名映射已支持（含**表名前缀**：库侧 `SqlSugarClientProvider` 按 DbContext 类型设置 `ConnectionConfig.ConfigId`，使 SqlSugar 全局实体元数据缓存按上下文类型分区，同一 CLR 实体类型在不同 DbContext 可各自使用 `{上下文名}_{表名}` 前缀而互不覆盖，建表与查询一致；见 `SqlSugarTablePrefixProbeTests`）；但 **schema 未映射**（SqlSugar `EntityNameService` 未暴露 schema 位）。值转换 `HasConversion` **已由 Provider 自行适配**（不依赖 SqlSugar 原生的 EF ValueConverter 支持）；代价是带转换器的实体插入需“插入 + 一次 `Updateable` 修正”两步（见第 13 条）。
6. 类型映射为最小实现，仅覆盖标量类型；列类型由 SqlSugar 推导。
7. 已知 SqlSugar 特性：连接自动关闭时会释放偶发空引用，`SqlSugarClientProvider` 中已做防御性处理。
8. 测试运行链为 **Microsoft.Testing.Platform**：自建测试用 xunit v3；官方 Specification Tests 包基于 xunit 2.x，用 `YTest.MTP.XUnit2` 适配到 MTP。运行器由仓库根 `global.json` 的 `test.runner` 统一指定，**在仓库根**直接 `dotnet test` 即可（测试工程目录内不放 `global.json`，裸跑会落到 VSTest 并报 MTP 冲突）。
9. **SqlSugar 实体元数据按 CLR 类型缓存**：应用若另有未经 Provider 映射的 SqlSugar 客户端先触及同一实体，其主键/自增/列名元数据可能不带映射，导致建表或写入不一致（实测复现过：普通客户端播种后，EF 插入变成显式写入 `Id=0`）。混用时需保证两边 `ConfigureExternalServices` 一致，或统一经由 Provider 写入。**该全局缓存键含 `ConfigId`**（`EntityMaintenance._GetEntityInfo`：`"GetEntityInfo" + type.GetHashCode() + type.FullName + ConfigId`）：本库已按 **DbContext 类型**设置 `ConfigId`，故同一实体在不同 DbContext 下可安全映射不同表名（前缀）；两个 SqlSugar 客户端仅当 `ConfigId` 相同时才共享缓存分区。建表路径 `CodeFirst.InitTables` 走 `GetEntityInfoNoCache`（每次重调 `EntityNameService`），不受此缓存影响。
10. 导航加载的边界：仅支持普通导航（引用/集合）；**跳过导航（多对多）与影子外键/影子键暂不支持**（查询侧会抛带路径的 `NotSupportedException`）。另：**多对多（跳过导航）在建表阶段即失败**——SqlSugar 无法为 EF 的共享类型联接表建表（见能力矩阵与 `SqlSugarSkipNavigationTests`）。
11. 全局过滤器：默认应用实体类型上声明的全部过滤器；`IgnoreQueryFilters()` 关闭**全部**，`IgnoreQueryFilters(names)` 只关闭**同名具名过滤器**（匿名过滤器不受具名忽略影响），与 EF 语义一致。
12. **`GroupBy` 的聚合投影已下推为 GROUP BY**：`g.Count()`/`LongCount`/`Sum`/`Min`/`Max`/`Average` 与 **`g.Any()` / `g.Any(pred)`**（分别改写为 `COUNT(主键) > 0` 与 `SUM(CASE WHEN pred THEN 1 ELSE 0 END) > 0`）均在 SQL 里完成；**`GroupBy(...).Where(g => ...)` 下推为 SQL `HAVING`**（谓词同样经聚合改写器，只允许 `g.Key` 与聚合；含非聚合（如 `g.ElementAt(0)`）时回退内存分组）——**注：此为性能下推，该形状此前已能正确回退内存分组，仅未下推**；“返回分组本身”的形态与 EF 一致走内存分组（取回行后分组）。
    **关于 `ToDictionary` / 嵌套分组（澄清）**：`ToDictionary` 与 backend `BaseController` 里内层的 `g.GroupBy(...)`（`g` 是 `IGrouping` → `IEnumerable`）**都是 `Enumerable`（LINQ-to-Objects）方法，不是 EF 查询运算符**（`System.Linq.Queryable` 不提供任何 `To*`）——它们**本来就在内存执行**，不存在“要不要下推 / EF 是否下推”的问题；我们的引擎只接管可查询部分（`GroupBy(k)`），随后由 `Enumerable` 在内存完成字典/嵌套分组构造（已有测试 `GroupBy_按键分组并可客户端构造字典`）。
    （`SelectMany` 已下推为 INNER JOIN；未下推的形状见《实现要点》。）
13. **值转换的写入成本**：有转换器的实体插入是“插入 + 一次 `Updateable` 修正”两步（因 SqlSugar 会强制把枚举写成数字）；单条插入不额外包事务时存在极短中间态。
14. `DatabaseFacade` 的关系型扩展：**（a）`GetConnectionString` / `GetDbConnection` / `GenerateCreateScript` 均已支持**——Provider 注册 `IRelationalConnection`（暴露 SqlSugar `Ado.Connection`）与 `IRelationalDatabaseCreator`（建表脚本：复用 SqlSugar CodeFirst 的列映射与 DDL 模板 + 补索引；实测 `关系型FacadeAPI_连接与建脚本均可用`）；**（b）`Migrate`/`MigrateAsync` 为明确的产品范围决策不做**（用户已确认不做数据迁移，建表统一走 `EnsureCreated`）。注意：`ProviderName` **属于已支持项**（由 `IDatabaseProvider` 提供），不属于此类。
15. **SQL / 错误日志（已实测验证）**：SqlSugar 的 SQL 与异常已接到宿主日志管线（`SqlSugarClientProvider` 里 `Aop.OnLogExecuting` / `Aop.OnError` → `ILoggerFactory`，分类 `SqlSugar.EntityFrameworkCore.Database.Command`）：
    - **SQL 用 `Information` 级**（对齐 EFCore 的 `Database.Command` 默认级别，宿主默认配置 `Default: Information` 下即可见）；参数值仅在开启敏感数据日志时输出。
    - **失败时记录异常**：SqlSugar 侧错误走 `Aop.OnError`（Error 级）；Provider **自身**抛的异常（如不支持的形状）在 `SqlSugarQueryCompiler` 的 `Execute` / `ExecuteAsync` / `AsAsyncEnumerable` 入口处捕获、**记录后原样重抛**（含查询表达式）——否则宿主中间件只回 HTTP 500、日志里看不到异常（这正是排查 backend `department/search` 500 时的痛点）。
    - 实测：backend 集成测试（`sqlsugar-sqlite`）下，宿主文件日志中 `SqlSugar` 行数 **0 → 5033**。
    - `SqlSugarPushdownDiagnosticsTests` 验证：钩子确实触发、日志能被捕获（含 `查询失败_异常落到宿主日志_且SQL以Information级可见`）；并顺带作为 **#3 下推验收工具**（集合展开取自身列=单条 SELECT + INNER JOIN；展开后访问引用导航=单条 SELECT + 额外 INNER JOIN；内连接=单条 SELECT + INNER JOIN；左连接下推=单条 SELECT + LEFT JOIN；投影后再过滤=单条取回源行且不含 WHERE）。局限：它**不是 EF 官方的 `Executing/Executed DbCommand` 事件**——没有 `RelationalEventId`、不过 `DbCommandInterceptor`（MiniProfiler 之类用不上）。要 EF 事件一致，可参考两条路线：以 `UseSqlite("Data Source=:memory:")` 打底 + `ReplaceService<>` 替换四个接缝，顺带注册 EFCore.Relational 的日志与拦截器基础设施；或直接引用 `Microsoft.EntityFrameworkCore.Relational` 自行调用 `CommandExecuting/CommandExecuted`。
16. **查询步骤内访问导航属性**：
    - **引用导航（单层、必需外键、目标表不重复）已下推为额外 INNER JOIN**：如 `SelectMany(u => u.UserRoles).Select(ur => ur.Role.Number)` 现在是**单条 SELECT + 两级 JOIN**（`SqlSugarQueryEngine.TryPushDownReferenceNavigations` 把 `ur.Role` 挂到新别名上，步骤带上“导航属性名→别名下标”映射）。
    - **集合导航 `Any`（内层谓词不含导航、且内层实体无全局过滤器）已下推为 EXISTS 子查询**：如 `Where(u => u.UserRoles.Any(r => r.RoleId == 2))` → `SqlFunc.Subqueryable<UserRole>().AS(内层表名).Where(sub => sub.UserId == u.Id && sub.RoleId == 2).Any()`（`SqlSugarSubqueryRewriter.RewriteNavigationCollections`；`AS` 显式指定内层表名，绕开全局缓存）。
    - **集合导航 `Any` 的内层再引用引用导航（单层、必需外键）也已下推**：如 `Where(u => u.UserRoles.Any(r => r.Role.Number == "viewer"))` → 外层 EXISTS + 内层嵌套 EXISTS（`SqlSugarSubqueryRewriter.InnerReferenceNavigationRewriter` 把 `r.Role.Number` 转成 `SqlFunc.Subqueryable<Role>().AS(表名).Where(nav => nav.Id == r.RoleId && nav.Number == "viewer").Any()`）→ 单条 SELECT。
    - 仍回退客户端求值的形状：子查询内层再套**集合导航**（如 `o.UserRoles.Any(x => x.Role.RolePermissions.Any(...))`）、多导航 / 多列或可选外键、目标表重复/自引用、以及“投影之后还有过滤/排序”的链。回退时会隐式加载所用导航（含嵌套链）保证结果正确。
    - 下推同时受“SqlSugar 不能在投影后再过滤/排序”的限制约束：可翻译子集由《投影后再过滤/排序：安全交换》处理；其余命中该限制的链仍回退，以免报错。
17. **谓词里的子查询（`context.Set<T>().Any(e => ...)` / `.All(e => ...)` / `inner.Select(x => x.Prop).Contains(item)`）已支持**：`Any` 重写为 SqlSugar 的 `SqlFunc.Subqueryable<T>().Where(...).Any()`（EXISTS）；`All` 依语义重写为 `Not(Subqueryable<T>().Where(x => !pred).Any())`（NOT EXISTS）；`Contains`-over-queryable（单成员投影形状）重写为 `Subqueryable<T>().Where(sub => sub.Prop == item).Any()`（EXISTS）。语义均与 EF 一致。`SqlSugarSubqueryRewriter` 在每次把步骤/批量谓词交给 SqlSugar 前统一重写（内层链上的 `IgnoreQueryFilters` 与全局过滤器都会被正确带入）。已覆盖：`Where` 谓词、终结算子谓词（`AnyAsync(pred)` 等）、批量写入谓词（`ExecuteDelete`/`ExecuteUpdate`）。未纳入：`Contains`-over-queryable 的**多成员/复杂投影**与 `Contains(实体实例)`（按主键匹配）形状——这两类会**明确报 `NotSupportedException`**（并给出改写为 `Any` 的建议），不再直落 SqlSugar 内部 NRE。
    **关键修复（曾长期失败）**：重写产物的 `.Where(...)` 参数必须是**裸 `LambdaExpression`**，与编译器生成的官方写法一致。早期版本选了 `Subqueryable<T>.Where(Expression)` 重载并手动 `Expression.Quote(...)` 包装，产出 `Quote(Lambda)`；SqlSugar 的 `SubWhere.GetValue` 里 `(argExp as LambdaExpression).Parameters` 面对 `Quote` 节点 cast 为 null → `NullReferenceException`（表现为批量删除在 `DeleteableProvider.Where → SubWhere.GetValue` 崩溃）。修法：改选编译器实际使用的 `Where(Func<T,bool>)` 重载并去掉 `Quote`（`SqlSugarSubqueryExpressionShapeTests` 锁死该形状）。

18. **SQLite 下 `decimal` 的存储精度（已知差异，决定不对齐）**：保持 **SqlSugar 默认映射**——decimal 建为 `decimal`（**NUMERIC 亲和**）→ 按 REAL(double) 存取：**比较/排序/聚合的数值语义正确，但 >15 位有效数字丢精度**；EFCore.Sqlite 用 `TEXT` 精确存储（实测对照见 `SqlSugarDecimalParityTests`）。
    **完整对齐（TEXT + 数值排序规则）已验证可行**（列级 `COLLATE` + 连接上注册数值排序规则 → 往返精确、比较/排序数值语义），**但未采用**：那属**数据库特定代码**（且 SQLite 内建 `sum()` 仍丢精度——EF 靠自定义聚合 `ef_sum`/`ef_avg`，SqlSugar 用不上）。

19. **SQLite 下 `long` 自增主键不可用（SqlSugar 默认行为，待其修复）**：SqlSugar 把 `long` 映射为 `bigint`，而 SQLite 的 `AUTOINCREMENT` 只允许 `INTEGER PRIMARY KEY` → **建表失败**（实测特征化 `SqlSugarIdentityTypeTests`）。Provider **不写数据库特定兜底**，留待 SqlSugar 修复；`int` 自增不受影响（`int` → `integer`）。

20. **JSON 列（`ToJson`）未支持**：SqlSugar 不识别 EF 的 JSON 列——会把 owned 类型当**独立表**建、主表没有 JSON 列，读回默认值（**静默错误**）→ Provider 改为**明确报错**（`SqlSugarJsonColumnTests`）。EFCore.Sqlite 支持（JSON 列为 TEXT，且可做 JSON 内查询，实测）。**重做前提**：SqlSugar 支持 JSON 列映射，或改走自建列映射/物化。

### 能力 ↔ 测试对照表（覆盖审计用）

> 约定：**新增能力必须在本表登记**（见上《开发约定》第 6 条）。下表测试文件均位于 `tests/SqlSugar.EntityFrameworkCore.Tests/`；官方规格测试另在 `tests/SqlSugar.EntityFrameworkCore.SpecificationTests/`。

| 能力                                                                                                                  | 测试文件                                                                                                                                                                                            | 关键用例（代表）                                                                                                                                                                                                                                                                                                                            |
| --------------------------------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 布尔谓词（裸成员 → `成员 = true`、`!成员` → `成员 = false`；SQL Server 没有布尔类型）                                 | SqlSugarNotPredicateProbeTests                                                                                                                                                                      | `裸布尔成员谓词被改写为等于_true`、`取反布尔成员被改写为等于_false`、`取反布尔谓词查询结果正确`、`SQLServer_裸布尔谓词与取反谓词均可用`（需 `WTA_PROBE_SQLSERVER`；默认跳过）                                                                                                                                                               |
| 查询运算符（Where/OrderBy/Select/分页/闭包折叠）                                                                      | SqlSugarQueryTests                                                                                                                                                                                  | `Where_OrderBy_Select_投影返回正确结果`、`闭包变量被折叠为常量`                                                                                                                                                                                                                                                                             |
| 终止符（First/Single/Count/LongCount/Any/All/ElementAt/Last/Contains/内存终止子/异步流）                              | SqlSugarQueryTests、SqlSugarQueryOperatorTests、SqlSugarMarkerAndTerminalTests                                                                                                                      | `终止运算符行为与_EF_Core_一致`、`终止符_LongCount与LongCountAsync`、`终止符_Last与LastOrDefault`、`终止符_Contains_实体按主键比较`、`编译查询_明确报不支持`                                                                                                                                                                                |
| 聚合（Sum/Min/Max/Average、带过滤）                                                                                   | SqlSugarQueryOperatorTests                                                                                                                                                                          | `聚合_Sum_Min_Max_Average`、`聚合_带过滤条件`                                                                                                                                                                                                                                                                                               |
| Distinct / Cast（含上下转型链）                                                                                       | SqlSugarQueryOperatorTests、SqlSugarCastToBaseTests                                                                                                                                                 | `Distinct_去重`、`上转过滤后下转回实体类型_可用`                                                                                                                                                                                                                                                                                            |
| 投影（匿名/记录/命名/标量、带参构造、矩阵）                                                                           | SqlSugarProjectionTests、SqlSugarProjectionMatrixTests、SqlSugarQueryTests                                                                                                                          | `投影到带参构造的记录类型`、`投影之后再过滤或排序_客户端兜底且结果正确`                                                                                                                                                                                                                                                                     |
| 投影后再过滤/排序（安全交换下推 + 非白名单回退）                                                                      | SqlSugarPushdownDiagnosticsTests、SqlSugarQueryOperatorTests                                                                                                                                        | `投影之后再过滤_已下推`、`投影之后再过滤_匿名投影_已下推`、`投影之后再过滤_含非白名单调用_回退且结果正确`、`投影之后再过滤_安全交换下推且结果正确`                                                                                                                                                                                          |
| 透传标记（AsNoTracking/AsTracking/IgnoreAutoIncludes/TagWith/AsQueryable/AsSplitQuery）                               | SqlSugarMarkerAndTerminalTests、SqlSugarQueryTests、SqlSugarNavigationAccessTests                                                                                                                   | `透传标记_IgnoreAutoIncludes_TagWith_AsQueryable`、`AsSplitQuery_当作忽略标记_结果不变`                                                                                                                                                                                                                                                     |
| 变更跟踪（默认跟踪/不跟踪/IdentityResolution/Clear/Entry）                                                            | SqlSugarDatabaseFacadeTests、SqlSugarNavigationAccessTests                                                                                                                                          | `AsNoTrackingWithIdentityResolution_按不跟踪处理`、`导航访问_与跟踪标记组合`                                                                                                                                                                                                                                                                |
| 写入：新增/更新/删除/只写修改列/自增回填                                                                              | SqlSugarSaveChangesTests                                                                                                                                                                            | `新增_回填自增主键并按映射列写入`、`更新_只写入被修改的列`                                                                                                                                                                                                                                                                                  |
| 事务（显式/自动/AutoTransaction/并发令牌）                                                                            | SqlSugarSaveChangesTests                                                                                                                                                                            | `显式事务_回滚丢弃写入_提交保留写入`、`并发冲突_抛出_DbUpdateConcurrencyException`                                                                                                                                                                                                                                                          |
| 批量写入 ExecuteDelete / ExecuteUpdate                                                                                | SqlSugarBulkOperationTests、SqlSugarExecuteUpdateTests                                                                                                                                              | `ExecuteDelete_按过滤条件删除并遵循全局过滤器`、`ExecuteUpdate_常量_捕获变量_列自增_空值`                                                                                                                                                                                                                                                   |
| 模型映射（表/列名 特性+Fluent、[NotMapped]、列属性、空 Guid 主键、ProviderNames）                                     | SqlSugarModelMappingTests、SqlSugarNotMappedPropertyTests、SqlSugarColumnFacetTests、SqlSugarFluentFacetTests、SqlSugarIndexAndRequiredTests、SqlSugarEmptyGuidKeyTests、SqlSugarProviderNamesTests | `Fluent_API_声明的表名与列名生效`、`Fluent_HasMaxLength_映射到建表长度`、`空Guid主键_按原值写入且不被改写`                                                                                                                                                                                                                                  |
| 表名前缀（同一实体类型跨 DbContext 用 `{上下文名}_{表名}`，建表与查询一致、互不覆盖；子查询内层表名经 `AS` 显式指定） | SqlSugarTablePrefixProbeTests、GroupJoinTableNamePropagationProbeTests、SubqueryableAsPlaceholderProbeTests                                                                                         | `单上下文_前缀建表名生效_原名表不存在`、`同一实体跨上下文_前缀建表与查询互不覆盖`、`GroupJoin_同一实体类型_跨上下文不同表名_子查询按当前上下文取表名`                                                                                                                                                                                       |
| 列长度（正值 → varchar(N)；null 或 ≤0 → 不限长 text）                                                                 | SqlSugarColumnFacetTests                                                                                                                                                                            | `可空性与长度映射到建表语句`（含 -1 不限长 → 建表无 varchar(N)）                                                                                                                                                                                                                                                                            |
| 库/表生命周期（EnsureCreated/EnsureDeleted/索引）                                                                     | SqlSugarEnsureCreatedTests、SqlSugarMarkerAndTerminalTests、SqlSugarIndexAndRequiredTests                                                                                                           | `EnsureCreated_首次为true_已存在为false`、`Database_EnsureDeleted_删表后可重建`、`唯一索引按模型创建并生效`                                                                                                                                                                                                                                 |
| 全局过滤器（默认/具名/匿名/IgnoreQueryFilters/随上下文变化）                                                          | SqlSugarQueryFilterTests、SqlSugarNamedQueryFilterTests、SqlSugarFilterShapeMatrixTests                                                                                                             | `具名忽略软删_租户过滤器仍生效`、`匿名过滤器不被具名忽略关闭`、`过滤器随上下文属性变化_切换租户`                                                                                                                                                                                                                                            |
| 导航加载（Include/ThenInclude/隐式 Include）                                                                          | SqlSugarIncludeTests、SqlSugarNavigationAccessTests                                                                                                                                                 | `Include_集合导航按外键分组挂载`、`ThenInclude_链式加载孙实体`                                                                                                                                                                                                                                                                              |
| 谓词内子查询（Any/All/Contains-over-queryable + 闸门 + 形状一致）                                                     | SqlSugarPredicateSubqueryTests、SqlSugarSubqueryRewriterTests、SqlSugarSubqueryRewriterGateTests、SqlSugarSubqueryExpressionShapeTests                                                              | `端到端_All_筛出子项全部满足的父项`、`集合导航Any_内层同一比较含两个导航_原样返回`                                                                                                                                                                                                                                                          |
| SelectMany 下推（集合导航/Where/多跳/内再投影）                                                                       | SqlSugarSelectManyAndGroupByTests、SqlSugarMultiHopSelectManyTests、SqlSugarPushdownDiagnosticsTests                                                                                                | `多跳集合选择器_下推为多级INNER_JOIN`、`集合选择器内再投影_下推为JOIN加投影`                                                                                                                                                                                                                                                                |
| 中间可选引用导航（可选外键）与 EF 对照                                                                                | SqlSugarOptionalNavigationParityTests                                                                                                                                                               | `可选中间引用导航_展开_与EF一致`、`可选中间引用导航_多跳展开_与EF一致`                                                                                                                                                                                                                                                                      |
| 引用导航/集合导航下推（JOIN / EXISTS / 嵌套 EXISTS）与回退闸门                                                        | SqlSugarPushdownDiagnosticsTests、SqlSugarPushdownGateFallbackTests、SqlSugarNestedNavigationFallbackTests                                                                                          | `展开后访问引用导航_已下推为JOIN`、`可选外键的引用导航_不回退则丢行_必须回退且结果完整`                                                                                                                                                                                                                                                     |
| GroupBy 下推（聚合 / Any / HAVING / 内存分组对照）                                                                    | SqlSugarGroupByPushdownTests                                                                                                                                                                        | `GroupBy_Where聚合_下推为HAVING`、`GroupBy_Any下推为条件聚合`、`GroupBy_返回分组本身时与EF一致地走内存分组`                                                                                                                                                                                                                                 |
| 左连接（LEFT JOIN 下推 + 回退对照）                                                                                   | SqlSugarLeftJoinTests、SqlSugarPushdownDiagnosticsTests、SqlSugarFilterShapeMatrixTests                                                                                                             | `左连接_已下推为LEFT_JOIN`、`左连接_无匹配行仍返回且值为空`、`左连接_具名忽略软删_只放开同名过滤器`、`左连接_投影前带过滤与排序_已下推`、`左连接_投影前带实体判空_已下推`                                                                                                                                                                   |
| 内连接（INNER JOIN 下推 + 回退对照）                                                                                  | SqlSugarInnerJoinTests、SqlSugarPushdownDiagnosticsTests                                                                                                                                            | `内连接_已下推为INNER_JOIN`、`内连接_结果正确且与EF一致`、`内连接_投影之后再过滤_回退且结果正确`、`内连接_内侧带过滤_并入ON`                                                                                                                                                                                                                |
| 分组连接（GroupJoin：聚合下推为标量子查询 + 回退对照）                                                                | SqlSugarPushdownDiagnosticsTests、SqlSugarGroupJoinFilterTests、SqlSugarEfSqliteParityTests                                                                                                         | `GroupJoin_分组被聚合消费_已下推为标量子查询`、`GroupJoin_Any谓词_已下推`、`GroupJoin_分组当集合使用_回退且结果正确`、`GroupJoin_内侧带过滤_并入子查询_已下推`、`GroupJoin_内层带全局过滤器_并入子查询_已下推`、`GroupJoin_内侧忽略过滤器_并入子查询_已下推`、`GroupJoin_内侧源带Select_回退且结果正确`、`分组连接_分组物化为集合_与EF一致` |
| 影子键 / 影子外键（明确报错，非回退）                                                                                 | SqlSugarShadowKeyTests                                                                                                                                                                              | `影子外键_SelectMany_明确报NotSupportedException`                                                                                                                                                                                                                                                                                           |
| 集合运算（Union/Concat 下推 + 去重/保留重复 + 标量投影 + 上方步骤 + 链式）                                            | SqlSugarSetOperationTests、SqlSugarSetOperationSqlShapeTests                                                                                                                                        | `Union_去重_下推为UNION_结果正确`、`Concat_保留重复_下推为UNION_ALL_结果正确`、`Union_标量投影_结果正确`、`Union_后接Where与Select_下推且结果正确`、`Union_后接OrderBy_结果正确`、`Union_链式_展平后结果正确`、`Union后接Where_SqlSugar包成子查询`                                                                                          |
| Reverse（有序翻转）                                                                                                   | SqlSugarReverseTests                                                                                                                                                                                | `Reverse_有序_结果倒序`、`Reverse_多级排序_逐级翻转`                                                                                                                                                                                                                                                                                        |
| 值转换（枚举→字符串 / DateTime→UTC / 写入、建表与**查询参数**）                                                       | SqlSugarValueConversionTests、PgEnumFilterProbeTests、SqlSugarInsertEnumCoercionProbeTests                                                                                                          | `枚举按转换器以字符串存储并读回`、`枚举转换列类型落到建表语句`、`按枚举过滤走转换后的字符串`、`插入枚举_一步写入_只发一条命令`、`按枚举集合过滤`、`枚举相等过滤在PG上不报类型错`（PostgreSQL，需 `WTA_PROBE_PG` 连接串；默认跳过）、`字典插入_仍被强转为整型`（机制特征化）                                                                 |
| 终结算子 Contains 下推（实体按主键 → 单条 SELECT；标量投影仍兜底）                                                    | SqlSugarContainsPushdownTests                                                                                                                                                                       | `Contains实体_下推为单条SELECT且结果正确`、`Contains实体_不存在_返回false`、`Contains标量投影_仍可用`                                                                                                                                                                                                                                       |
| 关自动开连接（IsAutoCloseConnection=false）的连接/事务生命周期                                                        | SqlSugarAutoCloseTests                                                                                                                                                                              | `关闭自动开连接_连接保持打开且复用同一实例`、`关闭自动开连接_事务回滚丢弃写入`、`关闭自动开连接_枚举期间再查询不报错`                                                                                                                                                                                                                       |
| decimal 行为（SQLite NUMERIC 亲和；比较/排序/聚合数值正确；超大精度特征化）                                           | SqlSugarDecimalTests                                                                                                                                                                                | `decimal_比较排序聚合_数值语义正确`、`decimal_超大精度值_受SQLite数值亲和限制_特征化`                                                                                                                                                                                                                                                       |
| 非导航 SelectMany（交叉/相关：客户端求值，与 EF 结果一致）                                                            | SqlSugarNonNavigationSelectManyTests、SqlSugarNonNavigationSelectManyParityTests                                                                                                                    | `非导航SelectMany_交叉_结果正确且回退客户端`、`非导航SelectMany_相关_结果正确`、`非导航SelectMany_交叉与相关_与EF一致`                                                                                                                                                                                                                      |
| 显式加载（Collection/Reference Load）                                                                                 | SqlSugarExplicitLoadingTests                                                                                                                                                                        | `显式加载_集合导航_可用`、`显式加载_引用导航_可用`                                                                                                                                                                                                                                                                                          |
| 端到端 schema 约束（真实 backend 模型：FOREIGN KEY + 唯一索引，跨 Provider）                                          | `backend/tests/Wta.Tests/Identity/SchemaConstraintTests.cs`                                                                                                                                         | `建库含外键约束与唯一索引`                                                                                                                                                                                                                                                                                                                  |
| 外键约束落库 + 数据库级级联 + 非法引用被拒                                                                            | SqlSugarForeignKeyTests                                                                                                                                                                             | `外键约束_已落到DDL_含级联`、`外键_数据库级级联删除_生效`、`外键_引用不存在的父_被拒绝`                                                                                                                                                                                                                                                     |
| JSON 列（ToJson）：明确报错（不静默）                                                                                 | SqlSugarJsonColumnTests                                                                                                                                                                             | `JSON列_明确报NotSupportedException`                                                                                                                                                                                                                                                                                                        |
| 多对多（跳过导航）：建表即失败——SqlSugar 无法为共享类型联接表建表（特征化）                                           | SqlSugarSkipNavigationTests                                                                                                                                                                         | `跳过导航_建表即失败_特征化`                                                                                                                                                                                                                                                                                                                |
| A 行审计（Intersect/Except 确实报错）                                                                                 | SqlSugarARowAuditTests                                                                                                                                                                              | `Intersect与Except_明确报错`                                                                                                                                                                                                                                                                                                                |
| 独立 DefaultIfEmpty（空集补一行默认值，与 EF 一致）                                                                   | SqlSugarDefaultIfEmptyTests                                                                                                                                                                         | `DefaultIfEmpty_与EF一致_实体与标量投影`                                                                                                                                                                                                                                                                                                    |
| decimal 与 EF 对照（常规值一致；超大值精度差异特征化）                                                                | SqlSugarDecimalParityTests                                                                                                                                                                          | `decimal_常规值_与EF完全一致`、`decimal_超大值_我们丢精度_特征化`                                                                                                                                                                                                                                                                           |
| 精度映射（HasPrecision → decimal(p,s) 落建表 DDL）                                                                    | SqlSugarHasPrecisionTests                                                                                                                                                                           | `HasPrecision_建表DDL与实际列类型_落到decimal精度`                                                                                                                                                                                                                                                                                          |
| 自增列类型（long 自增在 SQLite 上建表失败——SqlSugar 默认行为，特征化）                                                | SqlSugarIdentityTypeTests                                                                                                                                                                           | `Long自增主键_SQLite_建表失败_特征化`                                                                                                                                                                                                                                                                                                       |
| 数据库 Facade（ProviderName / ChangeTracker）                                                                         | SqlSugarDatabaseFacadeTests                                                                                                                                                                         | `Database_ProviderName_非空且并非sqlserver`                                                                                                                                                                                                                                                                                                 |
| 原始 SQL 命令（ExecuteSqlRaw / ExecuteSqlInterpolated / 异步）                                                        | SqlSugarRawSqlTests                                                                                                                                                                                 | `ExecuteSqlRaw_与ExecuteSqlInterpolated_可用`、`ExecuteSqlRawAsync_可用`                                                                                                                                                                                                                                                                    |
| FromSql（FromSqlRaw / FromSqlInterpolated / 后续组合）                                                                | SqlSugarFromSqlTests                                                                                                                                                                                | `FromSqlRaw_与FromSqlInterpolated_及后续组合_可用`                                                                                                                                                                                                                                                                                          |
| OfType / 实体继承（根类型恒等、下钻明确报错）                                                                         | SqlSugarInheritanceTests                                                                                                                                                                            | `OfType_根类型_恒等可用`、`OfType_派生类型_明确报NotSupportedException`                                                                                                                                                                                                                                                                     |
| 外部连接 + 共享事务（ADO.NET 与 EF 同一事务）                                                                         | SqlSugarSharedTransactionTests                                                                                                                                                                      | `AdoNet与EFCore_共用一个事务_提交`、`AdoNet与EFCore_共用一个事务_回滚`                                                                                                                                                                                                                                                                      |
| 数据库 Facade 关系型 API（连接 + 建表脚本）                                                                           | SqlSugarDatabaseFacadeBoundaryTests                                                                                                                                                                 | `关系型FacadeAPI_连接与建脚本均可用`                                                                                                                                                                                                                                                                                                        |
| 表达式翻译矩阵（字符串/空值/条件/日期/数学/枚举/集合/投影）                                                           | SqlSugarExpressionMatrixTests                                                                                                                                                                       | `表达式矩阵_已支持的形状结果正确`、`表达式矩阵_未支持的形状_明确报错`                                                                                                                                                                                                                                                                       |
| EF 官方行为对照（同数据同形状比对 / A 层形状的 EF 基准）                                                              | SqlSugarEfSqliteParityTests                                                                                                                                                                         | `EF支持的形状_结果与我们一致`、`EF不支持的形状_我们可运行_属更宽松`、`回退与边界形状_与EF对照`、`分组连接_分组物化为集合_与EF一致`、`EF基准_A层形状支持情况`                                                                                                                                                                                |
| 异步流（实体/匿名投影、枚举中再查询、事务内、SqlSugar 缺陷特征化）                                                    | SqlSugarPushdownDiagnosticsTests、SqlSugarQueryTests                                                                                                                                                | `异步流_实体投影_结果正确`、`异步流_匿名投影_仍可用`、`异步流枚举中再次查询_不报错`、`事务内_异步流读不丢写入`、`SqlSugar缺陷特征化_事务内GetAsyncEnumerable丢写入_关掉AutoClose则不丢`、`SqlSugar缺陷特征化_流式枚举中再查询会NRE`                                                                                                         |
| 宽模型建库（多实体 / 复合主键 / 外键 / 唯一索引 / 精度 / 枚举 / 不限长一次建全）                                      | SqlSugarWideModelEnsureCreatedTests                                                                                                                                                                 | `宽模型_一次建全表_二次调用返回false`、`宽模型_外键与唯一索引_在库中生效`                                                                                                                                                                                                                                                                   |
| 物化路径等价（`ToListAsync` / `GetAsyncEnumerable` / EF 物化三者一致）                                                | SqlSugarMaterializationEquivalenceTests                                                                                                                                                             | `两条物化路径_同查询结果等价`                                                                                                                                                                                                                                                                                                               |
| SaveChanges 失败异常契约（统一抛 `DbUpdateException`，底层异常保留为 `InnerException`，自动事务回滚）                 | SqlSugarSaveChangesTests                                                                                                                                                                            | 自动事务失败整体回滚 / `Never` 时残留部分写入（两用例）                                                                                                                                                                                                                                                                                     |
| 官方规格测试                                                                                                          | `…SpecificationTests/`                                                                                                                                                                              | `CompositeKeyEndToEndTestBase` 3 个用例                                                                                                                                                                                                                                                                                                     |

## 参考资料缓存（`.refs`，不入库）

EF Core / SqlSugar 官方源码缓存在仓库根 `.refs`（已 gitignore）。在仓库根执行：

```sh
git clone --depth 1 --filter=blob:none --sparse --branch v10.0.12 https://github.com/dotnet/efcore .refs/efcore
git -C .refs/efcore sparse-checkout set src/EFCore src/EFCore.InMemory src/EFCore.Relational src/EFCore.Sqlite.Core "test/EFCore.InMemory.FunctionalTests/TestUtilities" "test/EFCore.Specification.Tests/TestUtilities"
git clone --depth 1 --filter=blob:none --sparse https://github.com/DotNetNext/SqlSugar .refs/sqlsugar
git -C .refs/sqlsugar sparse-checkout set Src/Asp.NetCore2/SqlSugar
```

- **主参考**：`EFCore.Sqlite.Core` + `EFCore.Relational`（行为口径 / 生命周期 / 建表 / 值生成 / `DatabaseCreator` 契约）；`EFCore.InMemory` **仅看默认实现形态，不作为行为基准**（不生 SQL、无事务/约束语义）。
- **借鉴点**：`SqliteDatabaseCreator`（先判存在再删）、`RelationalValueGeneratorSelector`（值生成器口径）、`SqliteServiceCollectionExtensions`（服务注册清单）。
- SqlServer / Npgsql 参考属“重写 `QuerySqlGenerator`、接入关系型查询管线”的范本；本项目在 `IQueryCompiler` 处接管，只能借鉴服务注册与分层，不能照抄。

## 待办（TODO）

#### 缺口分层（判定口径，2026-10-08 确立）

判定一个项“是不是真缺口”，先问两个问题：**它在 `Queryable` 上还是在 `Enumerable` 上？它在表达式树内还是树外？** 树外的东西不是“查询形状”，不进 A/B。

**判定一个“新 API / 新形状”的归属（三步，按顺序；2026-10-09 补充）**

1. **它在 `Queryable` 上还是在 `Enumerable` 上？** 反射/源码一查便知。`Enumerable` 方法（`ToDictionary`、`ToList`、`g.GroupBy(...)` 等）**在表达式树之外**，不是查询形状，我们对它**没有翻译责任**。
2. **它在表达式树内吗？** 树外的一律按“调用方行为”看待，不进 A/B/C。
3. **EF 官方基准（`EFCore.Sqlite`）支持该形状吗？** 用 `SqlSugarEfSqliteParityTests` 同数据同形状比对：
   - EF **也报错/不支持** → **不是我们的缺口**（我们更宽松即可），例：选择器内再投影、多跳集合选择器（EF 报 `requires SQL APPLY`）；
   - EF 支持、我们**抛错或结果错** → 进 **A**；EF 支持、我们**回退但结果正确** → 进 **B**。

**反例（历史教训，勿重犯）**

- 把 `ToDictionary`、嵌套分组当成“待翻译的查询形状”——它们其实是 `Enumerable` 内存方法，本就不在 Provider 职责内（为此建的探针/依赖已清理）。
- 只按频次 grep（`Join`/`SelectMany`/`GroupBy`）就下结论 —— 频次是假象，**必须逐条核实真实形态**。
- 把“自己跑错命令”（在错误目录执行 `dotnet test`）当成工程缺陷 —— 先复现、再归因。

| 层                                                        | 判定标准                                                      | 行动项（在矩阵中的位置）                                 |
| --------------------------------------------------------- | ------------------------------------------------------------- | -------------------------------------------------------- |
| **A. Queryable/契约功能缺口**（EF 能跑、我们抛错 → 优先） | 表达式树内的查询形状或用户可见契约，EF 支持而我们抛错或结果错 | 见《能力矩阵》**与《表达式兼容矩阵》**中 `缺口 = A` 的行 |
| **B. 性能缺口**（结果正确，仅未下推）                     | 表达式树内、EF 下推、我们回退客户端求值                       | 见《能力矩阵》中 `缺口 = B` 的行                         |
| **C. 不纳入当前实现范围（但记录行为边界）**               | `Queryable` 上不存在 / 树外 / 属服务或关系型 API              | 见《能力矩阵》中 `缺口 = C` 的行                         |

> **“不属于查询形状”不等于“不属于 Provider 契约”**：C 层仍需记录**行为边界**（如级联删除到底由 Provider 实现、交给数据库约束、还是不支持）。
>
> **B 项验收标准**（不能只看“生成了 JOIN”）：① 回退结果正确；② 回退是否隐式加载导航 / 增加查询次数 / 扩大读取量；③ 哪些形状必须有 SQL 下推断言；④ 验收要覆盖过滤器、可选关系、空匹配与结果基数。

> 注意分工：**A 会弄坏用户代码（优先）**；**B 只影响性能**；C 不应出现在缺口清单里。
>
> A 层的可能闭合思路（尚未做）：① 跳过导航需多对多 JOIN（或同样客户端兜底）。
> （原“`Contains` 多成员投影需多列 EXISTS”已删：**EF 也不支持多成员 Contains**（实测）→ 不是缺口。）

#### 矩阵表达不了的其他待办（非能力项）

- **多方言建表契约（FK / 唯一索引）无真实实例验证**：库侧 `SqlSugarWideModelEnsureCreatedTests` 与 `SqlSugarForeignKeyTests` 均基于 SQLite（读 `sqlite_master`）；SqlServer / PostgreSQL / MySQL 的建表约束只有"假连接串 → SQL 生成"探针，未连真实库校验 `sys.foreign_keys` / `pg_index` / `information_schema.STATISTICS`。宿主 `SchemaConstraintTests` 的方言分支已移除（宿主集成测固定跑 SQLite 双 provider）。
- **schema 映射**（SqlSugar `EntityNameService` 未暴露 schema 位）
- **按 `DbType` 推导列类型（已调查，结论：不改）**：SqlSugar 按 CLR 类型 + DbType 自行推导（我们只覆盖显式类型/精度/自增列）。**实测发现 SQLite 下 `decimal` 的差异**（见已知限制 #18）：默认映射数值语义正确但 >15 位丢精度；**完整对齐需写数据库特定代码，故不做**。
- **官方测试扩展**：`StoreGeneratedTestBase` / `BuiltInDataTypesTestBase` / `DataBindingTestBase` / `NorthwindQueryTestBase`；当前阻塞于 SqlSugar 模型限制（非 public 构造函数、field-only 映射、异型主键），`NorthwindQueryTestBase` 另受 `Queryable.Join` 等形状影响
- **`ExecutionStrategy` 专有策略 / 级联删除与关系修复的边界**（写入与执行语义，C 层）
- **`IsAutoCloseConnection=false` 连接/事务生命周期（已加固）**：用例覆盖 连接保持打开且复用同一实例 / 事务提交 / 事务回滚 / **枚举期间再查询**（不报 NRE）/ `CanConnect`，见 `SqlSugarAutoCloseTests`。（更极端的并发/长事务仍未测。）
- **（已结论，不再待办）`AsAsyncEnumerable`：保持先物化**；真流式试过并放弃（两个实测缺陷，见已知限制 #4）

#### 已搁置（太复杂，暂不做；给出重做前提）

按**复杂度从低到高**推进时，以下项判定为“太复杂”暂时搁置（**不是**“EF 也不支持”，即确实是我们的缺口）：

- **`Intersect` / `Except`（A）**：SqlSugar **无原生运算符**；需用 `EXISTS`/`NOT EXISTS` 改写，且**实体操作数要按“全部列”比较**（对齐 SQL 语义，不能只比主键），成本高、易静默出错。
  **重做前提**：先定“按列比较”的生成策略（并明确只支持标量投影 / 单列键等子集），再逐形状加可判别断言。
- **`OfType<派生类型>` 下钻 / 实体继承多态（A）**：需把 TPH **判别列（影子属性）映射为真实列**，并按判别列**逐行物化具体 CLR 类型**；SqlSugar 物化器按 `T` 建行，做不到按行选类型。
  **重做前提**：SqlSugar 支持按行选择具体类型（或自建物化器）；否则维持“根类型恒等 + 下钻明确报错”。
- **影子键 / schema 映射（A / 非能力项）**：SqlSugar 模型层限制——影子属性无 CLR 属性（`where T : class, new()` 与列映射都绕不开）、`EntityNameService` 未暴露 schema 位。
  **重做前提**：SqlSugar 暴露相应扩展点，或改走“自建列映射 + 自建物化”。

> 另：`Cast<T>` 依赖实体继承的**下钻**形状，随 `OfType` 一并搁置（同样报明确异常）。
