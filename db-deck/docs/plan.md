# DbDeck 模块划分与开发计划

目标：在 `db-deck/` 下用 C#（Core 服务层）+ AwAUI（前端，`.awaui` + CSS）+ NativeAOT 单文件，按 `ref/dbx-main` 的功能边界 1:1 复刻 dbx 的前后端。不引入 Avalonia / WebView / JS 运行时。

模块编号同时作为 `bds` 任务前缀（如 `DBD-100`），依赖关系用 `bds dep add` 表达。

## 1. 分层与目录

```
src/DbDeck.Core/                 业务内核（无 UI 依赖，可单测，AOT 安全）
  Models/                        DTO：ConnectionConfig、QueryResult、TableInfo、AppSettings、SavedSqlItem…
  Persistence/                   AppPaths、StateStore(SQLite)、SecretCodec(AES-256-GCM)、DbDeckJson
  Kernel/                        ServiceRegistry
  ConnectionTypes/               YamlLite + ConnectionTypeRegistry（读 plugins/connection-types/*.yaml）
  Transports/                    SshTunnel（SSH 本地转发）
  Drivers/                       IDatabaseDriver / IDatabaseSession / DriverRegistry 及各数据库驱动
  Services/                      ConnectionManager、QueryExecutor、Settings/History/SavedSql、CoreHost
  Sql/                           SQL 脚本拆分、方言（后续：格式化、风险检测、结构差异）

src/DbDeck.App/                  前端壳（AwAUI）
  Program.cs / DbDeckApplication.cs  组合根与生命周期
  Services/AppServices.cs        Core 单例 + Store 注册 + UI 调度器
  Styles/app.css                 Quasar 风格设计令牌与组件样式（亮/暗）
  Stores/                        ReactiveStore 状态：ShellStore、ConnectionStore、ConnectionEditorStore、QueryStore、SettingsStore…
  Components/*.awaui             视图与可复用控件（后续从 App.awaui 拆出）
  App.awaui                      根布局

tests/
  DbDeck.Core.Tests/             xUnit：驱动、持久化、注册表、服务
  DbDeck.App.HeadlessTests/      HeadlessPlatform + 软件渲染：真实 App 组件冒烟/交互测试
```

对应 dbx 的层次：`src-tauri/src/commands/*.rs` → `Core/Services`（薄编排，每个命令一个服务方法）；`crates/dbx-*` → `Core/{Drivers,Sql,Transports,Formats}`；`apps/desktop/src/{stores,components}` → `App/{Stores,Components}`。

## 2. 后端模块（DbDeck.Core）

| 编号 | 模块 | dbx 对应 | 内容 | 状态 |
|---|---|---|---|---|
| DBD-100 | Core 底座 | `dbx-types` / `dbx-core/persistence` / `src-tauri/src/db` | 模型、状态库 SQLite、密钥加密、设置/历史/SavedSql、ServiceRegistry、CoreHost | 已有初版，单测通过 |
| DBD-101 | 连接类型注册表 | `plugins/connection-types/*.yaml`、`dialect_cmd.rs` | 解析 89 个 YAML 描述符与能力/Trait 映射 | 已有，核心解析完成 |
| DBD-110 | SQLite 驱动 | `dbx-driver-*` 的 sqlite 部分 | 连接/查询/DDL/表结构/数据分页/增删改/对象源码/多语句拆分 | 已有，单测通过 |
| DBD-120 | 连接管理 | `commands/connection.rs`、`connection_secrets.rs`、`core/connection` | 配置 CRUD、测试连接、连接/断开、SSH 隧道复用、凭据回填 | 已有初版，需补超时/错误码/凭据提示 |
| DBD-130 | 查询执行 | `commands/query.rs`、`query_cancel.rs`、`core/query` | 单条/多语句、取消、Page 分页、Explain、结果导出/导出前转换、大值延迟加载 | 初版（无取消/分页查询） |
| DBD-140 | 元数据/对象浏览 | `commands/schema_cache.rs`、`core/schema`、`objects.rs` | 数据库/Schema/表/视图/索引/外键/触发器/例程/DDL 源码、缓存与刷新 | 初版（SQLite 表/视图/列/索引/数据） |
| DBD-150 | 数据编辑 | `core/query`、`DataGrid*` | 单元格更新、插入/删除行、批量编辑、只读安全开关、SQL 预览 | 服务初版（UI 未接） |
| DBD-160 | 驱动生态（一）：网络 SQL | `dbx-driver-mysql`、`dbx-driver-postgres`、`dbx-driver-sqlserver` | MySQL、PostgreSQL、SQL Server 驱动：连接串、类型映射、分页、元数据、错误码 | 计划已调整（用户指示）：**只实现 SQLite / MySQL / Redis**，PostgreSQL、SQL Server 仅保留占位，不继续投入 |
| DBD-161 | 驱动生态（二）：文档/KV/搜索 | `dbx-driver-redis`、`dbx-driver-mongodb`、`dbx-driver-elasticsearch` | Redis（key 浏览/命令/PubSub）、MongoDB（集合/文档/JS 外壳）、Elasticsearch（REST/索引） | 进行中（`teradeck-9cc062.19`）：**只做 Redis**（已有 RESP2 客户端 + 本轮 key 浏览/PubSub）；MongoDB、Elasticsearch 仅保留占位，见 §6 |
| DBD-162 | 驱动生态（三）：其余类型 | `dbx-driver-*`、`dbx-sqlite-worker`、JDBC/Agent | DuckDB/Turso/RQLite/Oracle/Dameng/ClickHouse/… 按注册表优先级逐个接入；JDBC/Agent 复用外部进程 | 暂缓：不再评估/接入新驱动，DuckDB 探测结论仅作记录（§6），不实施 |
| DBD-170 | 导入导出与格式 | `commands/{csv_export,xlsx_export,table_export,table_import,database_export,sql_file}.rs`、`dbx-formats` | CSV/JSON/SQL/XLSX 导出导入、SQL 文件执行与列表、备份/转储 | 计划 |
| DBD-180 | SSH 隧道与凭据 | `commands/{ssh_config,ssh_keys,ssh_prompt,tunnel_profiles}.rs`、`port_forwards` | 密码/私钥/键盘交互认证、主机密钥确认策略、端口转发配置、隧道 Profile | 隧道底层已有（SshTunnel），凭据/配置待做 |
| DBD-190 | 设置/历史/任务 | `commands/{app_settings,history,saved_sql,task_history}.rs` | 设置读写与迁移、查询历史、收藏 SQL/文件夹/搜索、后台任务记录 | 服务初版 |
| DBD-195 | 生产安全/只读 | `core/safety` | 危险 SQL 确认、写入解锁、生产上下文标识、风险指标 | 计划 |
| DBD-199 | AI/MCP/插件运行时 | `dbx-mcp`、`dbx-ai-provider`、`dbx-plugin-runtime`、`core/ai` | MCP Server/客户端、AI 助手与工具审批、插件 manifest/下载 | 计划（低优先级，独立子系统） |

## 3. 前端模块（DbDeck.App，AwAUI）

| 编号 | 模块 | dbx 对应 | 内容 | 状态 |
|---|---|---|---|---|
| DBD-200 | 壳与布局 | `layout/AppToolbar`、`AppSidebar`、`AppTabBar`、`ContentArea`、`WelcomeScreen`、状态栏 | 工具栏、侧边栏、视图切换、欢迎页、设置页、模态框 | 已有初版（集中在 `App.awaui`） |
| DBD-201 | 组件拆分与公共控件 | `components/ui/*`（button/input/select/dialog/popover/toast/tooltip/tabs） | 把 App.awaui 拆成 `Components/*.awaui`；公共控件、Toast、错误横幅 | 计划（先做，降低后续 UI 成本） |
| DBD-210 | 连接对话框与侧边栏对象树 | `connection/ConnectionDialog`、`sidebar/ConnectionTree`、`TreeItem` | 多类型表单（SSH/SSL/Transport/颜色/分组/高级参数）、树展开/搜索/右键菜单/批量测试 | 初版（仅基础字段 + 扁平表列表） |
| DBD-220 | 查询编辑器 | `editor/QueryEditor`、`QueryHistory`、`SqlExecutionTargetPicker` | SQL 高亮/补全/括号/格式化（纯 C# 编辑器控件）、执行选中文/全部、历史面板、参数对话框 | 初版（单行文本框 + 全量执行 + 历史列表） |
| DBD-230 | 结果网格 | `grid/DataGrid*` | 虚拟滚动、列宽/冻结、排序/筛选、搜索、单元格详情（JSON/Hex/图片）、复制/导出、分页、执行耗时 | 初版（只读网格） |
| DBD-240 | 数据浏览与编辑 | `DataGrid*`、`structure/*`（表结构/DDL） | 表数据分页、单元格编辑、插入/删除行、结构查看、DDL 查看 | 初版（分页浏览） |
| DBD-250 | 标签页工作区 | `layout/EditorGroup*`、`tab_runtime_cache.rs`、`workspace_session.rs` | 多标签、分屏、会话恢复、最近关闭、标签切换器 | 计划 |
| DBD-260 | 设置与主题 | `settings/*`、`settingsStore` | 主题（亮/暗/跟随系统/自定义 token）、字体、编辑器设置、语言 zh/en、快捷键、设置导入导出 | 初版（主题/字号/默认驱动显示） |
| DBD-270 | 文档/Redis/KV/搜索专用界面 | `components/{document,redis,kv,search,etcd,consul,mq,…}` | Mongo/Redis/ES 等专用浏览与操作面板 | 计划（依赖 DBD-161） |
| DBD-280 | 导入导出/传输/备份界面 | `import/export/transfer/backup/diagram/lineage` | 导入导出向导、迁移与比较、ER 图、字段血缘 | 计划 |
| DBD-290 | 管理与 AI 界面 | `admin/*`、`ai/*`、`mcp/*`、`explain` | 用户/权限/进程、AI 助手、MCP 面板、执行计划 | 计划（低优先级） |

## 4. 里程碑与顺序

- **M0 底座（已完成）**：DBD-100/101/110/120/130/140/150 初版 + DBD-200/260 初版；Core 单测 18+ 通过、无头测试 4 通过、Debug 编译 0 警告 0 错误。
- **M1 壳与体验基线**：DBD-201 组件拆分与公共控件 → DBD-210 连接对话框补全（SSH/SSL/分组/编辑/删除/测试）→ 标签页（DBD-250 简化版）→ 设置完整化（DBD-260）→ 打包发布 NativeAOT 冒烟。
- **M2 查询与数据编辑**：DBD-220 编辑器（高亮/选中执行/格式化/历史）→ DBD-230 结果网格（虚拟滚动/筛选/导出/单元格详情）→ DBD-150+240 数据编辑闭环 → DBD-130 取消与分页。
- **M3 网络数据库驱动**：DBD-160 MySQL → PostgreSQL → SQL Server，各自带元数据与类型映射测试；DBD-170 导入导出；DBD-180 SSH 隧道接入连接流程。
- **M4 专用驱动与界面**：DBD-161/162 + DBD-270，按使用频率（Redis、MongoDB、DuckDB、ClickHouse…）推进。
- **M5 高级能力**：DBD-195 安全确认、DBD-280 迁移/ER/血缘、DBD-290 AI/MCP/插件（可独立评估范围）。

## 5. 约定

- 每个模块先写/补 Core 服务与测试，再接 Store 与 `*.awaui` 视图；Store 只做状态映射，业务在 Core。
- `TreatWarningsAsErrors=true`，所有公共行为先有 xUnit 或 Headless 测试再算完成。
- 连接类型描述符以 `plugins/connection-types/*.yaml` 为唯一来源，不在代码里硬编码类型清单。
- dbx 中依赖 WebView/JS/Node 的能力（CodeMirror、Vue 组件、Tauri 侧车）用 AwAUI 原生控件 + C# 重新实现，不引入浏览器内核。

## 6. 驱动范围与 DBD-161 专用驱动设计（任务 teradeck-9cc062.19）

**范围约束（用户明确指示）：现阶段只实现 SQLite、MySQL、Redis 三个驱动；其他驱动只保留占位，不再考虑。**

- 已实现：`SqliteDriver`、`MysqlDriver`、`RedisDriver`（`CoreHost.Build` 中注册，Core 单测覆盖；MySQL/Redis 已有本机实时冒烟）。当前按“先做 sqlite”优先完善 SQLite（见 §6.0）。
- 占位（不继续实现）：`PostgresDriver`、`SqlServerDriver` 现有代码保留、不再扩展（表数据编辑等缺口不再补）；MongoDB、Elasticsearch、DuckDB、ClickHouse、Oracle 等其他类型不建驱动、不加 NuGet 包，连接类型描述符/注册表保持原样，`DriverRegistry.Get` 找不到时按现有“不支持的数据库类型”路径报错，界面仍按描述符展示类型。
- `teradeck-9cc062.19` 因此只做 **DBD-161a Redis 专属 API**；MongoDB、Elasticsearch 仅保留占位；`DBD-162` 暂缓（DuckDB 探测结论仅作记录，不实施，见下文）。对应专属界面归 `DBD-270`（依赖本任务，不在本轮）。
- 实施约束：改 `DbDeck.Core/Drivers/RedisDriver.cs`（保持零第三方依赖），并在 `tests/DbDeck.Core.Tests` 补纯函数单测与（可用本机 Redis 时）实时测试；`CoreHost.Build` 注册表不变，`RedisDriverTests.Host_registers_mysql_and_redis_drivers` 断言保持不变；收尾执行 Core 全量测试与 Headless 重建测试。

**当前优先级（用户指示：“先做 sqlite!!!”）：SQLite 驱动按 `ref/dbx-main/crates/dbx-drivers/src/db/sqlite.rs` 逐项对齐，先于 Redis/MySQL 继续完善。**

#### 6.0 SQLite 驱动与 dbx 对齐现状（DBD-110/140 收尾）

已对齐并有测试覆盖（`tests/DbDeck.Core.Tests/SqliteDriverTests.cs`，Core 全量 182 项通过；Headless 27 项通过）：

- 路径与连接：`~` 展开、相对路径转绝对路径并自动建父目录、`file:` URI 解析（`mode/cache/immutable/nolock/vfs/psow`）、网络路径加 `?nolock=1` 并还原 UNC、已有非 SQLite 文件校验（含 `?mode=ro` 后缀）、附件库 `|`/`=`/文件名解析及保留名/空名报错、`PRAGMA busy_timeout = 10000`、`Pooling=False`。
- 加密与扩展：带密码且未编译 SQLCipher 时按 dbx 文案报错；`CipherAttempts`/`ApplyCipherKey`/`LoadExtensions`/`ParseExtensionSpecs`（URL 参数）已实现但本构建不可达。
- 兼容函数：`if`/`unistr` 由 `sqlite3_create_function_v2` 原生注册（修复了取句柄方式：优先公开属性 `SqliteConnection.Handle`，退回私有字段 `_handle`；`SqliteInterrupt` 同样修复，中断/取消与分页用例 26 项已重跑通过）；查询前 `NormalizeSqliteSql` 把 `if(` 改写为 `iif(`、`substring(` 改写为 `substr(`；`unistr` 支持 `\XXXX`/`\+XXXXXX`/`\\`，非法输入返回 NULL；注册失败信息 `SQLite compatibility function registration failed (if|unistr): …`。
- 查询与结果：`StatementReturnsRows` 判定、只读会话拒写文案、默认行数上限 10000 与 `Truncated` 截断、BLOB→`0x` 小写十六进制、TEXT 亲和列 BLOB 转文本、非有限 double→NULL、`MapTypeName`、`ParseTypeLength`。
- 元数据：`ListDatabasesAsync`/`ListSchemasAsync`/`ListTablesAsync`（`VIEW`/`BASE TABLE`）/`ListTableObjectsAsync`（列、索引、触发器；触发器 event/timing 按整段 SQL 大写文本判定，与 dbx 本地实现一致）/`GetTableSchemaAsync`（列、自增主键解析 `SqliteAutoincrementParser`、索引 `IsPrimary` 取 origin=`pk`、外键逐行 `fk_{id}`）/`GetObjectSourceAsync`。
- 连接测试凭据合并（`ConnectionManager.ResolveTestConfigAsync`，对应 dbx `credentials.rs::restore`）：显式新密码优先，否则在任一方 `SavePassword` 为真时沿用已保存密码。
- 语法归一化/脚本拆分：`SqliteCompat.NormalizeSqliteSql`、`StatementReturnsRows`、`SqlScriptSplitter` 均为托管词法实现，替代 dbx 的 `sqlparser`。

**与 dbx 的真实差距（未实现或有意保留的差异，后续按需处理）**：

- **无 SQLCipher / 加固加密**：NuGet 离线源只有 `Microsoft.Data.Sqlite` 与 `SQLitePCLRaw.bundle_e_sqlite3`，没有 SQLCipher 包，带密码连接直接报 “Encrypted SQLite support is not compiled in this build…”；dbx 默认启用 `sqlite-sqlcipher`。
- **无远程 worker / SSH SQLite**：dbx 的 `sqlite_worker` 远程句柄与远程路径探测未移植。
- **扩展加载未实测**：`LoadExtensions` 通过原生导出 `sqlite3_enable_load_extension`/`sqlite3_load_extension` 与句柄访问器调用，尚未用真实 `.dll/.so` 扩展实测。
- **`~user` Unix 形式不解析**（`SqlitePaths.NamedUserHome` 恒 null）。
- **外键 `OnUpdate/OnDelete` 恒为 null**（与 dbx 本地实现同样返回 `None`）。
- **`QueryResult` 额外信息**：`ColumnTypes` 仍填充、`ColumnSortables` 全 true（dbx 对应为空）；`TableInfo` 额外带 `Database/Schema`；`ListDatabasesAsync` 额外加 `main`（`Comment` 为路径）并过滤 `temp`；`ListSchemasAsync` 只返回 `main`。
- **`create_if_missing` 语义**：dbx 普通连接默认 `create_if_missing=false`，DbDeck 在非只读连接时自动建文件/目录（仅 `mode=ro` 严格校验存在性）；`BuildEndpoint` 在非内存/非 `file:`/非网络路径上自动建目录。
- **`GetTableSchemaAsync` 列信息**：`Type` 为原始声明，不填 `MaxLength/NumericPrecision/NumericScale`；`OrdinalPosition` 1 基。
- **`unistr` 边界**：`UnistrText` 支持 `\XXXX`/`\+XXXXXX`/`\uXXXX`/`\UXXXXXXXX`/`\\`，超出 `0x10FFFF` 或落在代理区时抛 `invalid Unicode codepoint: 0x…`；其余转义（如 `\n` 等）与 dbx 的细节差异未逐项比对。
- **App 层**：SQLite 编辑器不显示密码/密钥字段（`App.awaui` `_editorIsFileDb`，与 dbx 对 SQLite 不展示密码字段一致，但 SQLCipher 加密界面缺位）；`ListTableObjectsAsync` 对触发器不解析 `sqlparser` 的细节（如 `UPDATE OF col`）。
- **`CREATE TABLE` 自增主键解析**：`SqliteAutoincrementParser` 覆盖主要写法（`INTEGER PRIMARY KEY AUTOINCREMENT`、表级主键等），极端边角写法未与 dbx 逐一比对。

### 6.1 DBD-161a Redis 专属 API（优先级次于 SQLite）

现有 `RedisDriver`/`RedisSession` 已提供测试连接（AUTH/PING/INFO server 解析版本）、RESP2 命令执行（`SplitCommand` 支持引号转义、多语句、只读模式拦截写命令）、数据库列表、键表格、键类型/列信息、对象树映射与本机实时冒烟。本轮补齐：

- **Key 浏览**：`SCAN` 游标分页（带 `MATCH` 模式、`COUNT`，返回下一游标与是否结束），`TYPE` 类型识别，`TTL`/`PTTL` 过期信息，按类型读取值（`string`→GET、`hash`→HGETALL、`list`→LRANGE、`set`→SMEMBERS、`zset`→ZRANGE WITHSCORES、`stream`→XRANGE 摘要），集合类键按成员/field 与 score 映射为行。
- **PubSub**：在独立 TCP 连接上 `SUBSCRIBE`/`PSUBSCRIBE` 后以流式读取消息（`message`/`pmessage` 事件，携带通道、模式、载荷），支持 `UNSUBSCRIBE`/`PUNSUBSCRIBE`，`PUBLISH <channel> <message>` 返回订阅者数；回调或 `IAsyncEnumerable` 形式向调用方推送消息，生命周期与主会话解耦、可取消。
- 其余命令（INFO/CONFIG/写操作等）继续走通用命令输入框 `ExecuteQueryAsync`，不为每条命令单独加壳。

### 6.2 占位与暂缓项（仅记录，不实施）

- **MongoDB / Elasticsearch**：仅保留 `connection-types` 描述符占位，不新增 `MongodbDriver`/`ElasticsearchDriver`、不引入 `MongoDB.Driver` 或 ES 客户端包。
- **DBD-162a DuckDB（暂缓）**：此前探测 `DuckDB.NET.Data.Full` 1.5.6.1 可还原、Debug 构建 0 警告、`:memory:` 执行 `select 42` 正常；但 `dotnet publish -r win-x64` 报 IL2104/IL3053 裁剪/AOT 警告，在 `TreatWarningsAsErrors=true` 下会阻断发布，且原生 `duckdb.dll` 增大体积。按当前范围约束不接入，待后续明确需要时再单独评估（届时可考虑外置 worker 进程方案或对发布配置单独 `NoWarn`）。
- **Turso / RQLite / Oracle / Dameng / ClickHouse 等**：不处理。
