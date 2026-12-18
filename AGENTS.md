# SqlSugar.EntityFrameworkCore 项目规则

## 项目结构

- 独立仓，对外发布 NuGet 包 `SqlSugar.EntityFrameworkCore`
- `src/SqlSugar.EntityFrameworkCore` —— Provider 库（`net10.0`）
- `tests/SqlSugar.EntityFrameworkCore.Tests` —— 自建测试（xunit v3 + Microsoft.Testing.Platform）
- `tests/SqlSugar.EntityFrameworkCore.SpecificationTests` —— 官方 Specification Tests（xunit v2 + `YTest.MTP.XUnit2`）
- 根配置：`Directory.Build.props`、`Directory.Packages.props`（中央包管理）、`global.json`（测试运行器固定 MTP）、`Nuget.config`、`lefthook.yml`、`SqlSugar.EntityFrameworkCore.slnx`

---

# 核心规则（通用）

## 沟通

- 使用简体中文；简洁直接，及时互动
- 用户明确指令优先于既有项目约定
- 只读与改动分层授权：

  - 未明确修改指令时默认只读，禁止改删文件
  - 分析、解释、建议、查看代码/文档等只读操作可直接执行
  - 修改代码、增删文件、git 操作等必须有明确动词指令
  - 带语气词或符号、反问的都算问句；问句一律不算修改授权。只有用户显式确认才允许改文件，不允许偷着改
  - 回答问什么答什么，不加"但是"、不找补、不加戏

- 改文件前先给改动预览，多文件一次列全清单，等用户确认
- 一次只干一件事，不扩大范围

## 命令执行

- 不创建临时文件重定向命令输出；确需创建时使用 `.temp_` 前缀，用完立即删除
- CLI 生成的截图、日志、快照等产物视为临时文件，任务结束前删除
- AI 启动的辅助进程必须在任务结束前关闭并确认退出
- 不使用 `|| true` 忽略错误
- 不硬编码绝对路径，必要时先询问

## 代码规范

- 动手改文件前重读当前内容，确认未被手动修改
- 遵循项目现有模式：命名、默认值、注册方式以实际代码为准
- 代码和文档以简洁、不重复为优先，避免不必要复杂度
- 优先修改现有文件；精准修改，避免无必要重写
- 遵守 `.editorconfig`
- 结论必须基于实际代码、配置或命令结果；不臆测、不编造测试/构建结果
- 不并发写同一文件；同一文件的修改必须串行执行
- 清理代码时不删除与本次无关的注释

## 长输出规则

- 多行命令（build/test/format、git 操作、日志查询）必须在命令端截取摘要
- 只保留统计、计数或关键错误；变更多时只报计数或过滤后的清单
- 失败后不得原样重跑刷屏，排错只取关键错误
- `git status` 统一使用 `git status --porcelain=v1`

## 执行规范

- 字面与意图并重：先按字面执行；明显矛盾、省略、反讽或暗示时结合上下文判断，拿不准先问
- 已确认的指令、方案和承诺在当前会话持续有效；发现上下文缺失时主动说明并恢复，不擅自改变既定口径
- 仅大型任务（跨会话或涉及 5 个以上文件）先建立计划并经用户确认
- 是非问句直接给"是/否"结论，再附必要限定；禁止"应该会""理论上会"等模糊表述
- 不发散乱搜乱读；先定位后读取，按需读取目标文件
- 执行失败后只提取关键错误排查，不原样重复失败命令
- 删除与移动仅限用户明确点名并确认的文件
- 上下文控制：单次最多并行读取 3 个文件，优先目标段落；未变化内容不重复读取；单任务累计超过 10 个文件或 3000 行时停下汇报

---

# 库规则（本仓特有）

## 代码规范

- class 类型默认优先使用主构造函数
- 每个类型单独一个文件，文件名与类型名一致（抽象类型及其泛型可同文件；测试类可例外）
- 命名空间与文件夹结构一致（扩展方法所在类型可例外）
- `GlobalUsing` 仅使用官方命名空间，不使用三方库和项目内部命名空间
- **数据库特定代码只允许出现在 `SqlSugarDialect`**（例外见 README《开发约定》第 7 条：provider 名解析、`DatabaseType` 配置字段、对外枚举映射）；grep `DbType.` 与方言 SQL（`sqlite_master` / `PRAGMA` / 引号字面量）确认没有漏出方言文件
- 包版本统一登记在 `Directory.Packages.props`，不随手在 csproj 写版本号

## 测试与文档

- **每新增/修改一个能力，必须同时落地对应测试**，并在 README《能力 ↔ 测试对照表》登记；缺了就是没做完
- 下推类改动必须有可判别的"确实下推了"断言（SQL 形状或变更跟踪），不能只断言结果
- 新增能力后回头更新 README 的"已支持 / 不可下推 / 待办"，否则文档自相矛盾
- 公开 API 面（`UseSqlSugar` 重载、`SqlSugarProviderNames`、`PackageId`/`Description`）变更需同步 README

## 编译与测试

- 改动后 `dotnet build SqlSugar.EntityFrameworkCore.slnx`（Debug）
- 在**仓库根**裸跑 `dotnet test` 默认只跑 SQLite（自建 321 + 官方 3）；提交钩子也用它，不依赖 Docker。完整三库矩阵用 `bash run-tests-all-databases.sh`（脚本先启 compose 并设 `WTA_TEST_ALL_DB=1`，当前 325 + 3 全绿、0 警 0 错）
- 不要在测试工程目录内裸跑 `dotnet test`：那里没有 `global.json`，会落到 VSTest 并报 MTP 冲突
- 改动 C# 后执行 `dotnet format SqlSugar.EntityFrameworkCore.slnx`
- 测试只覆盖关键功能并保持输出精简；断言必须真实有效，禁止 `Assert.True(true)` 等无意义断言

## 提交规则

仅当用户明确说"提交/推送/commit/push"时执行。

- 只说提交时不要推送
- 只说提交某个目录时不要提交全部
- 提交前要清理没被 git 过滤掉的临时文件、日志、截图等
- Lefthook 钩子会依次跑 `.temp_` 拦截、`dotnet format`、`prettier`、`build + test`、`commit-msg` 空泛信息拦截；仅紧急情况用 `LEFTHOOK=0` 绕过
