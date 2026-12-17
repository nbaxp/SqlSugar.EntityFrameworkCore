# 结案记录：含子查询的批量删除在 Provider 下报 SqlSugar NRE

> 状态：**已解决**（修复 + 回归用例 + README 同步）。
> 结论：根因在 **Provider 自己的表达式重写器**，不在 SqlSugar、不在 `ConfigureExternalServices`。

## 1. 现象（修复前）

`SqlSugar.EntityFrameworkCore`（把 SqlSugar 封装成 EF Core Provider，拦截点在 `IQueryCompiler`）下，
**含子查询的 `ExecuteDeleteAsync`** 抛 `System.NullReferenceException`（Source=SqlSugar）：

```csharp
context.Set<LocalizedProperty>()
    .IgnoreQueryFilters()
    .Where(p =>
        p.EntityType == entityTypeKey &&
        !context.Set<TEntity>()
            .IgnoreQueryFilters()
            .Any(e => e.Id == p.EntityId && e.TenantId == p.TenantId))
    .ExecuteDeleteAsync(cancellationToken);
```

栈：`BulkDeleteCore → DeleteableProvider.Where → SubResolve.GetSubItems → SubWhere.GetValue`（NRE）。

## 2. 根因（已定位并证实）

Provider 的 `SqlSugarSubqueryRewriter` 把 `inner.Any(pred)` 重写成
`SqlFunc.Subqueryable<TInner>().Where(pred).Any()` 时，**选错了重载并多包了一层 `Quote`**：

- `Subqueryable<T>` 的 `Where` 重载有：`Where(Expression)`、`Where(Func<T,bool>)`。
- **编译器**给官方写法 `SqlFunc.Subqueryable<X>().Where(x => ...)` 选的是 **`Where(Func<T,bool>)`**，
  它的参数是**裸 `LambdaExpression`**。
- 重写器原先选了 **`Where(Expression)`**，并手动 `Expression.Quote(...)`，产出 **`Quote(Lambda)`**。
- SqlSugar 的 `SubWhere.GetValue` 里：`(argExp as LambdaExpression).Parameters` —— 面对 `Quote` 节点时
  cast 结果为 **null** → NRE。

### 决定性证据（A/B 同 client 对照）

同一个 Provider 建出来的 client、同一上下文、同一实体，只换表达式：

| 表达式                  | `.Where(...)` 参数节点 | 结果                                     |
| ----------------------- | ---------------------- | ---------------------------------------- |
| A 官方编译器生成        | 裸 `Lambda`            | OK：`DELETE ... WHERE NOT(EXISTS (...))` |
| B 重写器产出（修复前）  | `Quote(Lambda)`        | **NRE**                                  |
| A2 官方、内层参数改名   | 裸 `Lambda`            | OK（**证明与参数名无关**）               |
| B2 重写器、内层参数改名 | `Quote(Lambda)`        | NRE                                      |

→ 差异是 **`Quote` 节点**这一结构差异（`ToString()` 看不到），与参数名、与 `ConfigureExternalServices`
（已用「保留 `EntityNameService`、移除 `EntityService`」实验排除）都无关。

### 修复

- `WhereMethodOf` 改为选编译器等价的 **`Where(Func<T,bool>)`** 重载；
- 三处 `Expression.Quote(RebindToInner(...))` 去掉 `Quote`，直接传裸 Lambda。

## 3. 回归与验收

- `SqlSugarSubqueryExpressionShapeTests`：
  1. `重写产物_在真实client上与官方写法一样生成NOT_EXISTS`（含“参数必须是裸 Lambda”断言）；
  2. `端到端_ExecuteDelete_子查询_删除孤儿行`（形状与 backend 真实代码一致：外层+内层都 `IgnoreQueryFilters`）。
- `SqlSugarNavigationAccessTests.子查询Any_已支持`（原“已知差距”用例翻绿）。
- backend `LocalizedPropertyCleanupHostedService` 本就写成**单条 `DELETE + NOT EXISTS`**，无需改动，现已真正可运行。
- 全量：自建 **126** + 官方 **3** 全绿。

## 4. 相关文件

路径均相对本库根 `backend/src/Libraries/SqlSugar.EntityFrameworkCore/src/SqlSugar.EntityFrameworkCore`：

- `Query/Internal/SqlSugarSubqueryRewriter.cs`（**修复点**）
- `backend/src/Libraries/SqlSugar.EntityFrameworkCore/tests/SqlSugar.EntityFrameworkCore.Tests/SqlSugarSubqueryExpressionShapeTests.cs`（形状回归 + 端到端）
- `backend/src/Libraries/SqlSugar.EntityFrameworkCore/tests/SqlSugar.EntityFrameworkCore.Tests/SqlSugarNavigationAccessTests.cs`（翻绿用例）
- 参考（SqlSugar 源码，`backend/.refs/sqlsugar/Src/Asp.NetCore2/SqlSugar`）：
  - `ExpressionsToSql/Subquery/Items/SubWhere.cs`（`(argExp as LambdaExpression)`）
  - `ExpressionsToSql/Subquery/Subquerable.cs`（`Where` 重载列表）
  - `ExpressionsToSql/ResolveItems/MethodCallExpressionResolve.cs`（`Any` → `ListAny` 分支）
