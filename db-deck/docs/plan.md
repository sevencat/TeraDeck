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
| DBD-160 | 驱动生态（一）：网络 SQL | `dbx-driver-mysql`、`dbx-driver-postgres`、`dbx-driver-sqlserver` | MySQL、PostgreSQL、SQL Server 驱动：连接串、类型映射、分页、元数据、错误码 | 计划 |
| DBD-161 | 驱动生态（二）：文档/KV/搜索 | `dbx-driver-redis`、`dbx-driver-mongodb`、`dbx-driver-elasticsearch` | Redis（key 浏览/命令/PubSub）、MongoDB（集合/文档/JS 外壳）、Elasticsearch（REST/索引） | 计划 |
| DBD-162 | 驱动生态（三）：其余类型 | `dbx-driver-*`、`dbx-sqlite-worker`、JDBC/Agent | DuckDB/Turso/RQLite/Oracle/Dameng/ClickHouse/… 按注册表优先级逐个接入；JDBC/Agent 复用外部进程 | 计划（按需） |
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
