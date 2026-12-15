# DBX 架构研究（ref/dbx-main）

> 研究对象：`ref/dbx-main`（Rust + Tauri 2 的桌面/Web/CLI/MCP 数据库客户端，25 MB 单文件，支持 100+ 种数据库）。
> 目的：为 TeraDeck（.NET 11 + AwAUI，AOT，终端 + 数据库 + 远程桌面）提炼可借鉴、可复用的设计方式。
> 文中路径均相对 `ref/dbx-main/`。标注「推断」的内容是根据命名与依赖关系得出的，未逐行验证。

## 1. 产品与代码全貌

| 维度 | 事实 | 证据 |
| --- | --- | --- |
| 语言 / 运行时 | Rust workspace（resolver 2），`tokio` 异步运行时 | `Cargo.toml` |
| 桌面壳 | Tauri 2 + 大量 `vendor/` 补丁（wry / webview2 / updater / tiberius / rumqttc…），兼顾 Win7 兼容 | `Cargo.toml` `[patch.crates-io]`、`vendor/` |
| 发布 Profile | release：`panic="abort"`、`strip`、`lto`、`codegen-units=1`、`opt-level="s"` | `Cargo.toml` |
| Crate 数量 | 26 个 workspace 成员（`crates/*` + `src-tauri`） | `Cargo.toml` |
| 前端 | `apps/desktop`（Vue 3 + Vite + TypeScript，含 Pinia 风格 `stores/`、`composables/`、`components/`） | `apps/desktop/src/` |
| 其他入口 | `dbx-cli`、`dbx-web`、`dbx-mcp`、`packages/mcp-server`、`packages/plugin-cli`、`packages/cli` | `crates/`、`packages/` |
| 外部生态 | `plugins/`（连接类型描述符、SQL 方言、插件 SDK、JDBC、mappings、marketplace）与 `agents/`（Java/Go 的 Agent 驱动） | `plugins/`、`agents/` |

`crates/ARCHITECTURE.md` 明确规定了依赖方向与所有权（见第 2 节），并用 `scripts/core-architecture.test.mjs` 在 CI 中守卫依赖边界——**架构规则代码化**值得直接借鉴。

## 2. 分层与 crate 依赖

```text
desktop / web / cli / mcp
            │
         dbx-core                        应用编排层（唯一业务入口）
            ├── dbx-drivers ── dbx-sql ── dbx-types
            │       ├── dbx-types
            │       ├── dbx-platform
            │       └── dbx-sqlite-worker (仅协议，不带运行时默认值)
            ├── dbx-plugin-runtime ── dbx-types + dbx-platform
            ├── dbx-ai-provider ── dbx-platform
            ├── dbx-formats
            ├── dbx-sql / dbx-types
            └── dbx-platform
```

下层 crate 不得反向依赖 core（包括 dev-dependencies）；跨层测试集中在 `dbx-core/tests/`。各 crate 的「拥有 / 不应引入」边界表（`crates/ARCHITECTURE.md` 第 28-42 行）：

| Crate | 拥有的实现 | 不应引入 |
| --- | --- | --- |
| `dbx-types` | 连接配置、数据库身份、查询与元数据 DTO、JS 安全 JSON、MQTT/GridFS 记录 | 连接池、应用状态、驱动 SDK |
| `dbx-sql` | 解析、方言注册与加载、SQL 风险、DDL/DML、结构差异计划 | 查询执行、凭据、core 业务 |
| `dbx-drivers` | 原生驱动、隧道、JDBC/Agent 运行与分发、超时取消、SQLite 元数据读取 | 导入/迁移编排、配置持久化 |
| `dbx-formats` | CSV/XLSX/文本/时间格式与 ZIP 编码 | 数据库请求、连接管理 |
| `dbx-ai-provider` | 模型与 CLI 适配器、流式协议、事件与 token 用量 | 数据库工具执行、Agent 循环 |
| `dbx-plugin-runtime` | manifest、签名与安装、Marketplace、子进程会话与 host 请求 | 驱动实现、core 状态 |
| `dbx-platform` | 进程、路径、代理、下载、版本比较、共享用户提示网关 | 数据库身份与业务规则 |

补充：
- `dbx-core` 内部按业务目录组织：`connection/`（连接路由、凭据、运行配置、JDBC 配置、任务监督）、`query/`（查询编排、取消、事务、对象缓存）、`schema/`（元数据编排、表结构）、`data/`（导入导出、迁移、比较、备份）、`ai/`、`admin/`（Nacos/Consul/MQ/MQTT）、`persistence/`（本地存储、历史、配置、云同步）、`safety/`（生产安全、写入解锁）、`host/`（更新、外部集成）。
- **Feature 门控**：`mq-admin`、`openapi`、`duckdb-sidecar`、`dynamodb`、`sqlite-bundled` 等；平台提示/下载、`mq-admin` 等能力「显式启用」，避免只用类型或纯格式的消费者意外拉起驱动与应用层。
- 构建期代码生成：`dbx-types/build.rs` 消费 `plugins/connection-types/`，`dbx-sql/build.rs` 消费 `plugins/dialects/`，生成 Rust 枚举与嵌入 manifest，同时由 `pnpm generate:connection-types` 生成前端 TS 类型与 JSON。

## 3. 连接类型描述符：数据驱动的「连接类型注册表」

`plugins/connection-types/*.yaml`（约 75 个文件）是连接类型注册的**唯一事实来源**，覆盖 SQL、文档/向量库、KV、配置中心、消息队列、MQTT、通用 JDBC 等。`plugins/connection-types/README.md` 写明了设计原则：

- 每个描述符声明稳定 `dbType` ID、展示名、运行时模式、默认端口、`traits`、`capabilities` 能力矩阵、可选方言绑定、`formKind`（有限的前端表单种类，不是任意 YAML 表单引擎）。
- 兼容产品（profile）优先绑定已有方言并复用最近似连接器；只有协议/认证/连接字段/元数据/UI 工作流不同才需要新代码。
- 只有使用专属管理界面时才设置 `specializedSurface: true`，否则至少开启一项能力。

以 `mysql.yaml` 为例（节选）：

```yaml
dbType: mysql
order: 10
rustVariant: Mysql
label: MySQL
dialect: MySQL
runtimeMode: native          # native / external(agent) / file / plugin
mcpMode: direct
defaultPort: 3306
singleConnectionPool: false
metadataConnectionScoped: true
traits: { diagramSql: true, showSystemDatabases: true }
capabilities:                # 20 项能力开关
  queryExecution: true
  metadataBrowse: true
  objectBrowser: true
  tableDataEdit: true
  sqlExplain: true
  ...
```

`sqlite.yaml` 体现「本地文件型」差异：`runtimeMode: file`、`localFile: true`、`singleConnectionPool: true`、`skipTcpProbe: true`、`metadataConnectionScoped: false`，并挂接 `managedDrivers: sqlite-worker`。`plugin.yaml` 体现「外部运行时」：`runtimeMode: external`、`specializedSurface: true`、能力全关。

**对 TeraDeck 的意义**：这套「YAML 描述符 → 构建期生成枚举 + 前端表单 + 能力矩阵」的模式可以用「编译期常量 + 源生成器」或直接静态描述表替代；它让「新增一个连接类型」从写 UI 变成写描述符 + 实现驱动，且 UI 侧天然知道哪些功能该显示。

## 4. 驱动模型

### 4.1 三种运行时形态

| `runtimeMode` | 代表 | 机制 |
| --- | --- | --- |
| `native` | MySQL、PostgreSQL、Redis、MongoDB、SQL Server、Elasticsearch 等 | Rust 原生 crate（`mysql_async`、`tokio-postgres`、`tiberius`、`redis`…）直接编译进 `dbx-driver-*` |
| `file` / 嵌入式 | SQLite（`dbx-drivers/src/db/sqlite.rs`，3166 行）、DuckDB（sidecar worker） | 进程内或辅助 worker 进程，协议在 `crates/dbx-sqlite-worker/src/protocol.rs` |
| `external`（agent） | Oracle、JDBC 系（达梦、人大金仓、Hive…）、DuckDB sidecar、插件 | 主程序用子进程 + stdin/stdout JSON 行协议驱动 `agents/` 下 Java 或 Go 的 driver agent |

`crates/dbx-driver-agent/src/agent_driver.rs` 的 `AgentRuntimeClient` 是一套通用的长驻子进程 RPC：`spawn`、握手、`pending: HashMap<u64, oneshot::Sender<…>>` 请求表、`active_sessions` 引用计数、`CancellationToken` 取消、PL/SQL 调试会话通道（`PlDebugRequestGuard`）、stderr 尾环缓冲与进程回收（`startup_cleanup`）、恢复策略（`agent_recovery`，区分 `RecoveryScope`）。子进程用「一行 JSON = 一条消息」通信，大二进制走单独通道。

**意义**：把「外部驱动进程」抽象成统一的 `IAgentRuntime`，可以统一处理超时、取消、恢复、崩溃回收，而驱动作者只需实现 JSON 方法表。TeraDeck 未来接入 Oracle / SQL Server 等「有原生 .NET 客户端」的类型无需 agent；但若要做「可执行插件 / sidecar」，可沿用此模式。

### 4.2 驱动注册与分发

- 没有面向 native 驱动的统一 trait（Rust 侧未找到 `pub trait DatabaseDriver` 之类的定义）；`dbx-core/src/connection/mod.rs` 用 `PoolKind` 枚举（`Mysql` / `Postgres` / `Sqlite` / `Agent` / `Plugin`…）表达连接池种类，`connection/mod.rs` 中的 `macro_rules! dispatch_mysql!` 等按 `DatabaseType` 与 `MysqlMode` 静态分发到 `dbx-driver-mysql::mysql`、`manticoresearch`、`oceanbase_mysql`、`doris` 等模块。
- 方言侧：`dbx-sql-dialect` 加载 `plugins/dialects/*.yaml`（类型目录、类型别名与分类、DDL 能力、DDL 模板），`sql_dialect.rs` 与 `sql_dialect/inference.rs`（`TypeInferenceEngine`）用于补全、类型推断、DDL 生成。
- `dbx-driver-support` 抽取跨驱动复用件：`db.rs`（连接超时 `with_connection_timeout`、`PoolCheckoutStage/PoolCheckoutError` 连接池借出阶段错误、TCP 探活 `probe_tcp_endpoint`、TLS 证书、HTTP 代理、hex 编码）、`execution.rs`、`wkb.rs`（空间类型）、`ssh_tunnel.rs`、`http_tunnel.rs`、`dns_cache.rs`、`sql_config`/`ssh_config`、`query_messages`、`file_validator`。
- `dbx-drivers/src/db/` 聚合具体驱动与隧道：`ssh_tunnel.rs`（5167 行）、`proxy_tunnel.rs`、`transport_layer_tunnel.rs`、`http_tunnel.rs`、`sqlite_worker.rs`、`duckdb_worker_process.rs` 等。

**对 TeraDeck 的意义**：dbx 的强项在于「多实例/多产品的变体（`mysql_compatible.rs`、`doris.rs`、`starrocks.rs`、`tidb.rs`…）」被抽象为「统一基础驱动 + 方言/能力差异配置」；弱点在于分发是大量 `match`。.NET 侧应改为显式的 `IDatabaseDriver` 接口 + `DriverRegistry`，用 key 查表分发，扩展新库只需新增注册项，不必改分发代码。

### 4.3 连接配置模型

`crates/dbx-types/src/models/connection.rs` 的 `ConnectionConfig`（5917 行文件中）是典型的「扁平 + 可扩展」结构：

| 分组 | 字段（节选） |
| --- | --- |
| 标识 | `id`、`name`、`note`、`db_type`、`driver_profile`、`driver_label`、`color` |
| 端点 | `host`、`port`、`url_params`、`database`、`default_schema` |
| 凭据 | `username`、`password`（另有 `ConnectionSecretStore` trait 与 `session_credentials` 做会话级凭据） |
| 传输层 | `transport_layers: Vec<TransportLayerConfig>`（SSH 隧道 / HTTP 代理 / SOCKS 等可叠加层）、`ssl`、`ca_cert_path`、`client_cert_path`、`client_key_path` |
| 超时 | `connect_timeout_secs`、`query_timeout_secs`、`write_timeout_secs`（写入被截断时不可判断是否落库，schema 变更不受限）、`idle_timeout_secs`、`idle_disconnect_secs`、`manual_transaction_timeout_secs`、`keepalive_interval_secs` |
| 行为 | `init_script`、`attached_databases`、`show_system_schemas`、可见性过滤（`visible_databases` / `visible_schemas`）、`agent_java_options` |
| 变体 | `driver_profile` 指向 `mysql.yaml` 之外的产品 profile |

**注意**：`transport_layers`（可叠加的传输层）对 TeraDeck 很有价值——SSH 隧道不仅是「数据库的选项」，而是一个可叠加在任何连接（数据库、VNC、RDP）下面的统一能力。

### 4.4 执行结果与元数据模型

`crates/dbx-types/src/types.rs`（2564 行）定义核心 DTO。`QueryResult` 的设计要点：

```rust
pub struct QueryResult {
    pub columns: Vec<String>,
    pub column_types: Vec<String>,        // 与 columns 平行，可空
    pub column_sortables: Vec<bool>,
    pub rows: Vec<Vec<serde_json::Value>>,
    pub affected_rows: u64,
    pub execution_time_ms: u128,
    pub truncated: bool,
    pub session_id: Option<String>,       // 分页/游标式查询会话
    pub has_more: bool,
    pub deferred_large_value_cells: Vec<LargeValueCell>, // 大值延迟加载
    pub spatial_columns / spatial_values,
    pub raw_key_cells: Vec<OriginalKeyCell>,             // 行定位键（数据编辑）
    pub messages: Vec<QueryMessage>,      // 数据库服务端 notice/warning
    pub server_execute_time_us / query_timings_ms,
    pub elasticsearch_raw_body,
}
```

配套结构：`DatabaseInfo`、`SchemaInfo`、`CatalogInfo`、`TableInfo`、`ObjectInfo`（对象浏览器）、`ColumnInfo`（类型、可空、默认值、主键、唯一、精度、字符集、枚举值、注释）、`IndexInfo`、`ForeignKeyInfo`、`ConstraintInfo`、`TriggerInfo`、`PartitionInfo`、`ObjectSource`（对象源码）等。`QueryResult` 有手写 `Serialize`，把超出 JS 安全整数范围的整数转成十进制字符串（`impl Serialize for QueryResult` 注释 #7832），`deserialize_vec_or_default` 容忍 `null` 代替空数组。

**对 TeraDeck 的意义**：`QueryResult` 的「游标式分页（session_id + has_more）」「大值延迟加载」「行定位键」「服务端消息」四件事是「数据网格」能真正好用的关键；.NET 侧要注意不要直接 `System.Text.Json` 序列化 `long` 到 JS 数字时丢精度（TeraDeck 不跨 JS，可直接用强类型，但若未来有 Web/CLI 输出需同样处理）。

### 4.5 查询编排、取消与事务（core）

- `dbx-core/src/query/mod.rs`（9500+ 行）集中：`execute_sql_statement_with_options`、`execute_multi_core`（多语句、进度回调 `ExecuteMultiProgress`）、`QueryExecutionOptions`、`StatementTimeout`/`StatementScope`（区分读/写/DDL 超时语义）、手工事务（`begin_manual_transaction`、`execute_in_manual_transaction`、`commit/rollback`、`ManualTransactionKeepAlive` 心跳保活）、大值读取（`request_large_value`）、`query_cancel.rs` 的 `RunningQueries` 取消表。
- 错误分类：`PoolErrorAction`、`should_discard_pool_after_error`、`is_connection_error`、`is_pool_saturation_error`——**根据错误决定连接池是否丢弃物理连接**，这是连接池健壮性的关键点。
- 只读/写入解锁：`read_only_gate.rs`、`safety/write_unlock.rs`、`safety/production_safety.rs`——生产库写操作需要显式解锁。
- 连接池：`ConnectionPoolRegistry`、`ConnectionPoolReceipt`、`TransactionSession`、`metadata` 专用连接池（`METADATA_POOL_DEFAULT_LIMIT = 6`，SQL Server 为 1）、健康检查（`HEALTH_CHECK_PROBE_TIMEOUT = 5s`，Windows 半开 TCP 重传约 21s，所以必须单独设预算）。
- 取消与超时：`CancellationToken`、`task_supervisor.rs`、`task_client_session_id(task_kind, task_id)` 把长期任务（导入导出、备份）绑定到会话。

## 5. 插件系统（`dbx-plugin-runtime`）

- Manifest（`plugins/manifest.schema.json`、`crates/dbx-plugin-runtime/src/plugins/manifest.rs`）：带 `SUPPORTED_PLUGIN_MANIFEST_VERSION = 1` 的版本号、权限白名单。
- 权限模型（`SUPPORTED_PLUGIN_PERMISSIONS`）：`host.events`、`host.binary`、`host.workbench`、`host.filesystem`、`host.plans:read`、`host.schema:read`、`host.storage`、`host.ai`、`host.clipboard:read`、`host.data:read`、`host.connections:read`/`:edit`、`host.observe:queries|connections|ai|transfers|plugins`、`host.network:<origin>`（最多 64 个 origin）、`host.openUrl:<origin>`（仅 http/https、禁止通配符）。
- Host API 版本 `1.5.0`，特性 `host.requestUserInput`；插件反向调用宿主的方法以 `host/` 为前缀，宿主禁止插件 manifest 声明该前缀方法。
- 进程通信：JSON 行协议（`FRAME_KIND_JSON`、`MAX_JSON_MESSAGE_BYTES = 8 MiB`、`MAX_JSON_LINE_BYTES` 放宽到 64 MiB 以兼容旧 `stdio-jsonl` 插件）、二进制帧（64 MiB）、请求超时 30s、用户输入挂起上限 4 个/会话、`MAX_PROMPT_PAUSE = 600s`。
- 连接生命周期方法：`connection/test`、`connection/connect`、`connection/disconnect`、`connection/action`（`PLUGIN_CONNECTION_*_METHOD`）。
- 提供 `PluginRegistry`、`PluginHost`、`PluginDriverSession`、`JDBC` 会话管理（`jdbc_sessions.rs`）、`marketplace.rs`、签名/安装/生命周期、`host.rs` 处理插件反向调用。

## 6. 安全与凭据

- `ConnectionSecretStore` trait + `session_credentials.rs`（会话级凭据不与持久化配置混合）。
- `safety/write_unlock.rs`、`production_safety.rs`、`risk_metrics.rs`。
- TLS：自定义 CA 与 mTLS 证书（`apply_tls_certificates`），curl/reqwest 构建器不接受「未找到证书就静默回退到系统信任库」。
- 插件 origin 白名单、manifest 签名校验、可见性过滤（不暴露系统 schema）。

## 7. 前端与界面结构（高层）

- `apps/desktop`：Vue 3 + TypeScript。`src/stores/`（状态）、`src/composables/`、`src/components/`、`src/lib/plugins/`、`src/types/generated/`（由连接类型 YAML 生成）、`src/styles/`。
- 典型工作区（来自 README 与 docs 命名）：侧边栏连接树 → 标签页 + 多个 SQL 编辑器 + 结果网格（数据网格/ER 图/对象浏览器/表结构编辑/导入导出/数据迁移/结构比较/备份）；另有 AI 助手面板、MCP 管理、全局搜索工作台、查询超时提示等。
- 界面能力与描述符 `capabilities` 一一对应：由能力矩阵驱动「显示哪些按钮/面板」。

## 8. 可借鉴的 10 条模式（面向 TeraDeck）

1. **连接类型描述符（数据驱动注册表）**：`dbType` + 能力矩阵 + 默认端口 + 表单种类 + 方言绑定。→ TeraDeck 用静态描述表 + 源生成/手写注册，统一产出「连接编辑器表单」与「能力开关」。
2. **统一的查询结果 DTO**：列/类型/行/受影响行数/耗时/截断/游标 session/大值延迟/行定位键/服务端消息。→ 先定义好这套 `QueryResult`，后续加库不改 UI。
3. **传输层可叠加（`transport_layers`）**：SSH 隧道/HTTP 代理是独立的可组合层，池与驱动只认「已打通的数据流」。→ TeraDeck 的 SSH 隧道、代理、未来 VNC/RDP 的 SSH 跳板都走同一个 `ITransport`。
4. **错误分类驱动连接池行为**：`PoolErrorAction` / `should_discard_pool_after_error` / 断线判定 / 连接饱和。
5. **游标式分页 + 大值延迟加载**：`session_id` + `has_more`、`LargeValueCell` 避免一次性拉爆内存。
6. **超时语义按语句类型区分**：读 / 写 / DDL / 手工事务 / 元数据池各有预算与保持心跳。
7. **外部运行时（agent/sidecar）统一为 JSON-lines 子进程 RPC**：握手 + 请求表 + 取消 + 崩溃回收 + 恢复策略。
8. **安全边界前置**：只读门、写入解锁、生产安全、凭据与配置分离、插件权限白名单与签名。
9. **构建期生成 + CI 架构守卫**：YAML → Rust 枚举 / TS 类型；`core-architecture.test.mjs` 校验依赖方向与功能转发。
10. **能力矩阵驱动 UI**：是否显示对象浏览器、数据编辑、ER 图等由 `capabilities` 决定，而非硬编码。

**不建议照搬**：Rust 侧的 `match`/宏分发（.NET 用接口 + 注册表）；把 9500 行集中在一个 `query/mod.rs`（应按连接、查询会话、事务、导出拆小）；对 Tauri/WebView2/Win7 的大量 vendor 补丁；跨语言 JDBC Agent（.NET 生态有更多原生客户端）。

## 9. 与 TeraDeck 的映射（初步，详见 `docs/design.md`）

| DBX 概念 | TeraDeck 对应（.NET 11 / AOT） |
| --- | --- |
| `ConnectionConfig` + 描述符 | `ConnectionProfile`（强类型核心字段 + `Settings: IReadOnlyDictionary<string,string>` 扩展包） |
| `DatabaseType` 枚举（构建期生成） | `IDatabaseDriver.Descriptor`（静态 `ConnectionTypeDescriptor`，启动时由注册表聚合） |
| `QueryResult` | `QueryResult` 记录类型（AOT 下用 `JsonSerializerContext` 或直接进程内强类型传递） |
| `PoolKind` / 分发宏 | `IDatabaseDriver.CreateSessionAsync(profile, transport, ct)` |
| Agent / Plugin 子进程 | 预留 `IExternalDriverHost`（JSON-RPC over stdio），一期不做 |
| `transport_layers` | `ITransport`（直连 / SSH 隧道 / 代理可链式包装） |
| `ssh_tunnel.rs` | TeraDeck 的 SSH 连接本身即可作为其他连接的底层通道（复用 motty 式连接共享） |
