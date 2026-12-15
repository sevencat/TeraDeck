# uniTerm 架构研究（ref/uniterm-main）

> 研究对象：`ref/uniterm-main`（Go + Wails v3 桌面/Web/Server 一体化终端与数据库客户端，单二进制发布）。
> 目的：为 TeraDeck（.NET 11 + AWAUI，AOT，终端 + 数据库 + 远程桌面）提炼可借鉴、可复用的设计方式。
> 文中路径均相对 `ref/uniterm-main/`。标注「推断」的内容是根据命名与依赖关系得出，未逐行验证。

## 1. 产品与代码全貌

| 维度 | 事实 | 证据 |
| --- | --- | --- |
| 语言 / 运行时 | Go 1.26.2，桌面壳 Wails v3.1.0（`github.com/wailsapp/wails/v3`） | `go.mod` |
| 前端 | Vue 3 + Pinia + Element Plus + xterm.js；`wails.json` 指定 `frontend` 目录 `./frontend` | `wails.json`、`frontend/src/` |
| 构建 | `Taskfile.yml` 按 OS 分派 `Taskfile_windows/linux/darwin/android.yml`，变量 `APP_NAME/GOOS/VERSION/ARCH/TAG` | `Taskfile.yml`、`Taskfile_*` |
| 定位 | 终端（SSH/Telnet/Mosh/Serial/Raw TCP/Local/WSL）+ 文件传输（SFTP/SCP/FTP/FTPS/SMB/WebDAV/S3/Local/WSL file/Zmodem）+ 远程桌面（RDP/VNC/SPICE/X11）+ 数据库 30+（含 Redis/MongoDB/Elasticsearch/OpenSearch、JDBC 插件、国产库）+ K8s/Docker/Podman/nerdctl/WSLC + 监控 + AI Agent/MCP server + 云同步 + 导入器 | `README.md` |
| 入口 | `main.go`（约 43KB）+ `app_*.go`；另有 `cmd/uniterm-gateway/main.go`（多租户 Web Gateway）与 server build（`serverpolicy`、`server_web_extension.go`） | `main.go`、`cmd/uniterm-gateway/` |
| 后端包 | `backend/{session,store,credentials,database,ai,sync,container,k8s,proxy,tunnel,mcpclient,localsrv,recorder,serverpolicy,update,webproxy,platform,firewall,netscan,packetcap,importer,utils,log,kdf}` | `backend/` |

**总体架构特征**：Wails v3 单 `App` 巨型绑定层（`app.go` + `app_terminal.go`/`app_database.go`/`app_ai.go`/`app_file_transfer.go`/`app_mcp.go`/`app_container.go`/`app_remote_desktop.go`/`app_windows.go`），前端通过 Wails 绑定的方法直接调用 Go；后端以 `Session` 统一接口贯穿所有连接类型（终端、文件传输、远程桌面、数据库都实现它），以 `SessionManager` 的字符串 `switch` 作为工厂；凭据、配置、同步各自独立成包，用「加密字段清单 manifest」串起。前端用 Pinia 管理 tab/panel/session，并自行做字节裁剪。

## 2. App 绑定层：Wails 方法即 API

`app.go` 的 `App` 持有：`sessionManager *session.SessionManager`、一组 store（`connectionStore/settingsStore/identityStore/proxyStore/localStateStore/quickCommandsStore/notesStore/skillsStore/commandsStore/tunnelStore/terminalHistoryStore/recentStore/favoriteStore` 等，均来自 `backend/store`）、`syncService *sync.SyncService`、`tunnelService *session.TunnelService`、`credentialStore *credentials.Store`、`dataDir`、`storesReady`、`errCh`/`startupErr`，以及 `emit(name, data...)`（封装 `a.app.Event.Emit`）。

各文件绑定方法数量（约）：`app.go` 150、`app_database.go` 103、`app_terminal.go` 86、`app_ai.go` 53、`app_mcp.go` 43、`app_container.go` 40、`app_file_transfer.go` 39、`app_remote_desktop.go` 14、`app_windows.go` 9。

代表性方法名：

- 终端（`app_terminal.go`）：`CreateSession(sessionType, config) (*session.SessionInfo, error)`、`SessionStart`、`CloseSession`、`ListSessions`、`SessionWrite`、`SessionResize`、`SessionGetCwd`、`SessionInjectCwdHook`、`SessionSetCwdTracking`、`SessionFillPasswordPrompt`、`SessionStartZmodem`/`SessionEndZmodem`、`DuplicateSSHChannel`、`setupJumpHostTunnel`、`sessionJumpHostChain`、`RegisterSessionForPanel`、日志开关等。
- 数据库（`app_database.go`）：`GetDatabases/GetSchemas/GetTables/GetTablePage/GetTableSchema`、`CreateDatabase/DropDatabase/DropSchema/CreateTable/DropTable/DropView/TruncateTable`、`ExecuteQuery/ExecuteStatement`、`DBDefaultTableQuery/DBPagedTableQuery`、`ExecuteSQLScript`、`DumpTable/CopyTable`、`DBInsertRow/DBUpdateRow/DBDeleteRow/DBBrowseTable/DBUpdateRowsAtomic`、`DBPreviewCSV/DBImportCSV`、`AddColumn/ModifyColumn/DropColumn/AddIndex/DropIndexOp`、`GetDBCapabilities`，以及大量 `Redis*`（`ScanKeys/GetKeyInfo/SetString/Hash…`）、MongoDB、Elasticsearch 方法。
- 事件名：`store:connections:changed`、`store:settings:changed`、`tunnel:state`、`sync:conflict`、`sync:completed`、`app:startup-error`、`app:visibility`、`terminal:cwd`、`terminal:password-prompt`、`sftp:transfer` 等。

**设计要点**：
- 绑定层很「薄」但也很大：每个方法只做参数校验 → 调后端服务 → 必要时 emit 事件；真正的状态在各 store 与 session 中。
- 所有前后端通信都是「方法调用 + 事件推送」两种：前端调用方法拿结果，后端用 `emit(name, data)` 通知增量状态（连接变更、会话状态、数据传输进度、同步冲突）。
- `storesReady`/`startupErr` 表达「存储异步初始化完成前不接受操作」，与同步服务的异步初始化（见第 8 节）配套。
- `serverpolicy`（server build）用 `application.ServiceOptions.MethodFilter` 只登记策略允许的 Wails 绑定方法，策略来自环境变量 `UNITERM_SERVER_POLICY`/`UNITERM_SERVER_POLICY_FILE`，失败即 fail-closed（可选组拒绝 + 需 `iAcceptRisk:true` 才启用），拒绝错误 `ErrDenied="blocked by server policy"`。

**对 TeraDeck 的意义**：TeraDeck 走进程内 UI 不需要「每操作一个绑定方法」；但应保留同样的两件事——**服务层方法即用例**（App 层不含业务逻辑）+ **事件总线推送状态变更**（连接/会话/传输/同步状态由后端 emit，ViewModel 订阅）。`storesReady` 的「就绪门」思路也适用于「配置库异步加载完成前禁用写操作」。

### 2.1 多租户 Web Gateway（`cmd/uniterm-gateway/main.go`）

`UserAccount`（bcrypt 密码）、`SessionClaims`、每个用户一个 headless `uniterm-server` worker 进程、反向代理到该 worker。`server_web_extension.go` 提供 headless web console 的流式读写适配（如 SFTP `OpenFileReader/OpenFileWriter`）。

**意义**：「桌面与 Server build 共用同一套 Go 后端，只是绑定方法白名单不同」是值得记的边界设计；TeraDeck 一期不做 server build，但保持「核心逻辑与 UI 壳无关」即可将来复用。

## 3. 核心领域模型：统一的 `Session`

### 3.1 `Session` 接口（`backend/session/session.go`，1428 行）

```go
type Session interface {
    ID() string; Type() string; Title() string; Status() SessionStatus
    Connect(config ConnectionConfig) error; Disconnect() error; IsConnected() bool
    Resize(cols, rows int) error; SetPendingSize(cols, rows int)
    Write(data []byte) error
    SetOnDataCallback(cb func([]byte)); SetOnBinaryCallback(cb func([]byte))
    SetOnStatusChangeCallback(cb func(SessionStatus))
    SetZmodemMode(bool); EndZmodem([]byte); IsZmodemMode() bool
}
```

`SessionStatus`：`connecting / connected / disconnected / error`。

**关键决策**：**所有连接类型都实现同一个 `Session` 接口**——SSH、本地 Shell、WSL、Telnet、Mosh、串口、TCP、SFTP/SCP/FTP/SMB/S3/WebDAV、RDP/VNC/SPICE/X11、文件型 session，甚至数据库（`DatabaseSession`）、Redis、MongoDB、Elasticsearch。对文件传输与远程桌面来说，`Write`/`SetOnBinaryCallback` 是被「降级/复用」的通道；对数据库来说 `Connect(config)` 就是建连接、`Write` 实际不被使用（推断：SQL 走 `app_database.go` 的方法而不是 session 的 `Write`）。这样做换来的是：`SessionManager` 一套生命周期、前端一套「会话列表/状态/事件」模型。

### 3.2 `ConnectionConfig`：上帝结构体

`ConnectionConfig` 约 300 行，一个结构体容纳所有连接类型的字段（节选）：

| 分组 | 字段 |
| --- | --- |
| 标识 | `ID/Name/Type/Host/Port/User/GroupId` |
| SSH | `SSHAlgorithms *SSHAlgoConfig{Mode,KeyExchanges,Ciphers,MACs,HostKeys}`、`AuthType`、`KerberosRealm`、`IdentityId`、`Password`、`TOTPEnabled/TOTPSecret`、`KeyPath`、`KeyContent`、`PostLoginScript/PostLoginExpectSteps` |
| 远程桌面 | `RdpFixedWidth/Height`、`RdpEnableNLA`、`RdpSecurityMode`、`RdpDomain`、`RdpAdminSession`、`RdpQuality` |
| 本地 | `ShellPath/ShellArgs/Cwd/LocalDir` |
| 串口 | `Serial*` |
| 数据库 | `DBType/DBName/DBParams`、`Es*`、`Redis*`（含 Sentinel） |
| 隧道/代理 | `TunnelSSHConnID`、`ProxyId` |
| Web/安全 | `WebInsecureTLS` |
| 其他 | `SFTP/FTP/SMB/S3/VNC/K8s/Container/X11Desktop/WorkspaceMembers/WorkspaceLayout` |

**评价**：优点是配置序列化/加密字段清单/表单映射都只面对一个结构；缺点是任何类型都会看到并可能误填无关字段，前端表单只能按 `Type` 判断显示哪些。TeraDeck 应采用「共享核心字段 + 按 Kind 的强类型选项对象（`SshOptions`/`DbOptions`/`LocalOptions`…）」的等价设计，避免整个配置变成可选字段大杂烩。

### 3.3 `SessionManager`（`backend/session/manager.go`）

- `sessions map[string]Session`；`Create(sessionType, config)` 用 `uuid.New()` 覆盖 `config.ID`，按 `switch sessionType` 创建：`ssh/sftp/scp/rdp/vnc/local/wsl/wsl-file/local-file/database/monitor/telnet/mosh/spice/ftp/smb/webdav/s3/serial/tcp/redis/mongodb/elasticsearch/opensearch→ElasticsearchSession、valkey→RedisSession、x11-desktop`。
- `Init()` 清死会话；`Close` 幂等；`Get/List/CloseAll`；`AddStatusListener` 做 keepalive 跟踪（Android 前台服务）。

**评价**：字符串 `switch` 工厂在 Go 里低成本但不可扩展（新增类型要改 `manager.go`）；TeraDeck 应用 `ISessionFactoryRegistry`（按 `SessionKind` 注册工厂），新增连接类型只加注册项。

### 3.4 `baseSession`：嵌入复用 + 异步 emit 的背压设计

所有 session 嵌入 `baseSession`，它提供：

- `statusListeners`（额外状态观察者）、`dataTaps`（额外数据观察者，供 MCP 作业 tap）、`statusTaps`（可移除）、`pendingCols/pendingRows`、zmodem 状态机、`lastReadTime`、`outputLogWriter`、`idleSignal`（`RecordReadActivity`/`waitIdle`）。
- **异步 emit 机制**（`startEmitLoop`）：内存队列容量 64，`emitFlushInterval=16ms`，`emitBlockWatchdog=3s` 后降级为 drop-oldest，`emitStopWait=2s`。注释说明：前端 xterm 回调是同步的，直接调用会背压 PTY/SSH readLoop。
- **二进制（zmodem）输出合并器**：`binaryQueueChunks=512`、`binaryFlushMaxBytes=64KB`，无损背压（与文本数据的可丢弃策略不同）。

**意义**：这是「**终端数据流不能因为 UI 慢而卡死后端读循环**」的正面样本——把「读线程 → UI 线程」之间做成有界队列 + 定时刷新 + 过载降级策略。TeraDeck 在 .NET 中用 `Channel<byte[]>`（有界，`BoundedChannelFullMode.Wait/DropOldest` 按文本/二进制分流）+ UI 帧批量消费即可复现；关键是**区分可丢（普通终端回显）与不可丢（zmodem/文件传输）**。

## 4. SSH 与隧道/代理

### 4.1 `SSHSession`（`backend/session/ssh_session.go`，1258 行，`golang.org/x/crypto/ssh`）

- 握手重试：`dialSSHWithCipherFallback`/`dialSSHWithAuthRetry`。
- `keyboardInteractiveChallenge`：输入经 `authAnswerCh` 回显/退格/Ctrl+U，120s 超时。
- TOTP、编码转换（GBK/Big5/ShiftJIS 等，流式 decoder + `decodeLeftover`）、编码后的逐输入字节转码。
- 远端 OS 检测（`for_Windows`）、distro 探测（`/etc/os-release`）、OSC7 cwd 跟踪，并通过辅助 SSH 通道跟踪 Linux cwd。
- `sshClientRef` 引用计数支持「**通道克隆**」（`DuplicateSSHChannel`）：同一已认证连接派生多个 channel。
- `pwPrompt`：sudo/su/doas 密码提示人工确认，不自动发送。

同包还有：`MoshSession`（SSH 启动 mosh-server 拿 key/UDP 端口，再以 `github.com/unixshells/mosh-go` 作客户端）、`TelnetSession`（IAC 协商/NAWS/自动登录）、`SerialSession`（`go.bug.st/serial`）、`TCPSession`、`LocalSession`（Windows ConPTY `github.com/UserExistsError/conpty` + admin broker；Unix pty `github.com/creack/pty`；OSC7 hook 注入、msysShell 编码过滤、默认 pendingSize 200×60）、`WSLSession`（嵌入 `*LocalSession`，`wsl://<distro>` 伪 Shell）、`DatabaseSession`（`*sql.DB`，`database/sql` 池 5/2/5min，BuildDSN→NewDBWithDial→Ping）、`RDPSession`（本地 TCP→WebSocket 代理，协议由前端 IronRDP WASM 跑）、`VNCSession`（WebSocket↔TCP 代理给 noVNC），以及 `SPICESession`/`X11DesktopSession`/`FTPSession`/`SFTPSession`/`SCPSession`/`SMBSession`/`S3Session`/`WebDAVSession`/`LocalFileSession`/`WSLFileSession`/`container_exec_session.go`（`ExecPTY`/`ContainerFileBackend`/`RawStream`）/`RedisSession`/`MongoSession`/`ElasticsearchSession`。

**特别值得注意的差异**：uniterm 的 **RDP/VNC/SPICE 协议跑在前端 WASM（IronRDP/noVNC）**，Go 只做本地 TCP↔WebSocket 代理与连接/认证辅助（`RDPSession` 内含 CREDSSP/X.224/DER/RDCleanPath 解析与 mTLS/utls）；而 motty 是纯 Go/自研协议后端 + 自绘 UI。TeraDeck 的 AOT 约束下更像 motty 的「后端协议 + 统一视图」，但可参考 uniterm「代理 token」的做法：`proxy_registry.go` 的 `ServeSessionProxiesOverHTTP` 在 server build 下为 RDP/VNC/SPICE 的 WebSocket 代理走路由 token（`/api/web/session-proxy/<token>` + lookup）。

### 4.2 认证、主机密钥、Identity

- `ssh_auth.go`：`makeSSHAuthMethodsForAttempt`——password/key/keyText/kerberos/agent + keyboard-interactive fallback + TOTP 包装；`savedPasswordChallenge` 无交互拒绝策略。
- `hostkey.go`：`HostKeyChangedError`、known_hosts、`onceGrant` 一次性放行 TTL 10 分钟、`hostKeyEmitter` 注入（把「需要确认」事件推给前端）。
- `identity.go`：`Identity`（可复用凭据）、`IdentityStoreData`、`MaterializeIdentity`（把 identity 引用物化为 password/key/keyText）。
- `ssh_config.go`：算法模式 `compatible/secure/custom`，默认含 `mlkem768x25519-sha256` 等。
- keepalive：`SSHKeepAliveEnabled/Interval`，默认 90s。

### 4.3 代理与隧道

- `proxy.go`：`Proxy{ID,Name,Kind,Host,Port,User,Pass,Enabled}`、`ProxyStoreData`、`ProxyResolver`、`ProxyIDSystem="system"`、`ProxyDialFunc`、`ProxyHTTPTransportProxy`、`dbProxyDial`。
- `tunnel.go`：`TunnelMode`（`TunnelLocal/TunnelRemote/TunnelDynamic`）、`Tunnel{ListenHost/Port, TargetHost/Port, Upstream *SocksProxy, AutoStart, AutoReconnect…}`、`TunnelStoreData`/`TunnelState`。
- `tunnel_service.go`：`TunnelService`（session 隧道 + user 隧道）、`StartChain(ctx, []ConnectionConfig, targetHost, targetPort, upstream)` 支持多跳链。

**意义**：「代理是全局可复用对象，连接按 `ProxyId` 引用」+「隧道链 `StartChain`」+「DB 的 DialContext 可注入代理/隧道」三条组合起来，就是 dbx `transport_layers` 的等价物。TeraDeck 应把 `ITransport`（直连/代理/SSH channel）作为一切连接（终端、数据库、远程桌面）的底层原语。

## 5. 数据库层（`backend/database`）：Provider + Dialect 两级抽象

### 5.1 `Provider` 与 `Dialect`

- `Provider` 接口：`DSN`、`DriverName`、`Dialect`、`GetDatabases/GetSchemas/GetTables/GetTablePage/GetTableSchema`、`DumpTable`，以及 DDL（`CreateDatabase/DropDatabase/CreateTable/DropTable/DropView/TruncateTable/CopyTable/AddColumn/ModifyColumn/DropColumn/AddIndex/DropIndex`）。
- 注册表：`providers map[string]Provider` + `Register/NewProvider`；可选接口 `AggregateStateRewriter`（推断：聚合状态如 MySQL `--safe-updates` 改写）。
- `Dialect` 接口：`Name/Quote/QualifyTable/QualifiedTable/DefaultTableQuery/PagedTableQuery/Placeholder/PingQuery/BuildInsert/BuildUpdate/BuildDelete/PrepareConn/GetCapabilities`；配套 `ExecViaDialect`。
- provider 族：mysql 族（mysql/mariadb/tidb/oceanbase/doris/starrocks/gbase8a/greatsql/goldendb）、postgres 族（kingbase/opengauss/…）、sqlserver、oracle、clickhouse、sqlite（含 rqlite）、DM/GBase8s、JDBC 插件。

**设计要点**：**Provider 管「连什么库、如何建 DSN 与元数据查询」，Dialect 管「SQL 怎么拼」**；UI 通过 `GetCapabilities` 决定功能显隐（与 dbx 的 `capabilities` 同构）。compatible 产品（TiDB/Doris/Kingbase…）绑定已有 Provider 族，只覆盖差异。

### 5.2 连接建立（`engine.go`）

`parseParams`、`BuildDSN`、`NewDB`、`NewDBWithDial`——`DialContextFunc` 可注入代理拨号；`dialSeq` 为每次会话生成唯一网络名以避免 `go-sql-driver` 全局注册冲突（各驱动族各自构造含自定义 `Dial` 的 connector）。`schemaTimeout=60s`，`configureDBPool`，`queryStrings/queryAny/QueryRowsStream`，`scanToAnyCol/scanToString`。

### 5.3 执行与结果（`executor.go`）

- `queryTimeout=30s`、`scriptTimeout=10min`。
- `QueryResult{Columns []QueryResultColumn{Name,Type}, Rows []map[string]any, HasMore bool}`；`ExecResult{Affected,LastInsertID}`。
- `ExecuteQuery/executeQueryArgs`：Pin conn → `Dialect.PrepareConn` → `QueryContext`；`guidColumns` 处理。
- `ExecuteStatement`、`ExecuteScript`（`ScriptResult{Executed,FailedLine,FailedSQL,Error,AffectedTotal}`）。
- `SplitScript`（`scriptsplit.go`，含 delimiter 处理）。
- `table_operations.go`：`BrowseOptions/RowUpdate/CSVColumnMapping/CSVPreview`、`buildBrowseSQL`、oracle/sqlserver 分页包装、`UpdateRowsAtomic`、`PreviewCSV/ImportCSV`。
- `safeident.go`：`SafeMyIdent/SafePgIdent/SafeDefaultLiteral`。

**评价**：列名为 `Rows []map[string]any`（每行一个 map）简化了前端序列化，但列顺序与重复列名不可靠，也不利于大结果集；TeraDeck 应以 `Columns[] + Rows[Jagged]` 或类似 dbx 的强类型行模型为主，分页游标/`HasMore` 与「大表浏览分页」分开建模。`SplitScript` 的 delimiter 处理 + `ScriptResult`（失败行号/SQL/已执行数）对「SQL 脚本编辑器」很实用。

### 5.4 JDBC 子进程桥（`jdbcbridge` + `provider_jdbc.go`）

Go `database/sql/driver` 把请求经 stdio JSON-lines 发到常驻 JVM 子进程；客户端 `Client` 用 id→chan Frame 多路复用，`GetClient` 在进程死时自动重启，`errProcessDead` 触发 `database/sql` 的 `ErrBadConn` 重试。`JDBCPluginConfig{DBType "jdbc_<id>", Name, Jar, DriverClass, URLTemplate, Dialect, DefaultPort, InitSQL, DefaultParams, Enabled}`，插件存 `jdbc_plugins.json`，dialect 预设从 provider 注册表派生。

**意义**：与 dbx 的 Java/Go agent 同思路。TeraDeck 用 .NET 原生客户端（MySqlConnector / Npgsql / Microsoft.Data.Sqlite…），一期不需要；但「把 driver 的 `DialContext` 注入代理/隧道」和「每次会话唯一网络名避免驱动全局冲突」两点值得移植。

## 6. 持久化、凭据与同步

### 6.1 `backend/store`：单文件 + 加密字段清单 + 原子写

`filestore.go` 是唯一真相源：`SecretFile{File, Paths}` 清单 `SecretFiles` 列出 JSON 文件中的敏感路径（如 `connections.*.password/keyContent/totpSecret`、`identities.*.password/keyContent`、`proxies.*.pass`、`tunnels.*.upstream.pass`、`ai.models.*.apiKey`、`mcp_clients.json` headers/env、`sync-keychain.json` 的 entries、`settings.json` 的 `ai.models.*.apiKey`），配 `ClearAllSecretFields`、`SecretFileByName`、`ErrNoCipher`（fail-closed）。

`docs/dev/2026-10-12-store-persistence-unification.md` 记录的统一模型：

- 统一 `saveEncryptedFile`/`loadEncryptedFile` 信封；**加密前 JSON 的 sha256 hash 做 hash-skip**（内容未变不重写）；**无加密器拒绝保存明文**（`ErrNoCipher`）；`wire` 格式 `enc:v1:<b64nonce>:<b64cipher>`。
- `atomicWriteFile`：tmp 同目录 + fsync + rename，Windows 重试 20×5ms。
- 解析失败 `quarantineCorrupt` 改名 `.corrupt-<ts>`；**解密失败返回错误、不隔离**（避免把「尚未解锁」误判为损坏）。
- 各 store 类（`connection_store.go`、`settings_store`、`ai_config_store`、`ai_session_store`、`skills_store`、`commands_store`、`terminal_history_store`、`local_state_store`、`tunnel_store`、`proxy_store`、`identity_store`、`recent_store`、`favorite_store`、`notes_store`、`mirror_notes_store`、`quick_commands_store`、`mcp_client_store`、`jdbc_plugin_store` 等）：`ConnectionStore` 有 `PasswordStore` 接口、`lastSavedHash`、`SetLegacyKeychain` 迁移、`ForceSave`（用于 re-key）。

### 6.2 `backend/credentials`：字段级加密 + 主密钥

- `crypto.go`：前缀 `enc:v1:`，`EncryptField/DecryptField`（AES-256-GCM，随机 nonce，Base64）。
- `meta.go`：`credentials.meta` 记录 `Mode`（`keychain`/`master-password`）与 `Salt`。
- `store.go`：主密钥来源两种——OS keychain 存随机 key，或主密码 PBKDF2（`backend/kdf`，注释提到 600k iterations）派生并缓存；`DirHash` = dataDir 绝对路径 sha256 作为 keychain 条目作用域；`Status{Mode,Unlocked,NeedsSetup,KeychainLost,DecryptFailed,ExistingSecrets}`；`AutoUnlock`；`Unlocked()`；re-key；`Keychain` 接口 `Get/Set/Delete/List`。
- `file_secret_store.go`：无 OS keychain 的 server build 用加密 JSON 文件替代 keychain。

**评价**：这是 uniterm 最成熟的部分——**明文字段级加密 + 文件级 hash-skip + 原子写 + 损坏隔离 + 未解锁与损坏区分 + 启动时 key 丢失诊断状态**。尤其「无加密器拒绝保存明文」与「解密失败不隔离」两条 fail-safe 原则值得直接移植到 TeraDeck 的 `SecretStore`。

### 6.3 `backend/sync`：消费方定义接口 + 快照三方合并

- `SyncService` 持有 `configDir/dataDir/repoPath/keychain *Keychain/configStore/passwordStore/stores []SyncableStore`。
- `SyncableStore` 接口（`BlobName/ExportPlain/ImportPlain`）**定义在消费方 sync 包**，store 结构化满足；依赖方向 `store → credentials`，sync 不 import store 模型（`backend/store must not import backend/sync`）。
- `SyncResult` codes：`upToDate/pulled/pushed/overwroteRemote/overwroteLocal/configured/configuredAndPulled`；`ConflictInfo{LocalTime,RemoteTime}`；`ErrWrongSyncPassword="WRONG_SYNC_PASSWORD"`。
- 后端：`git.go`（go-git CloneOrOpen/Push/Pull）、`webdav.go`、`sftp.go`、`s3.go`、`smb.go`、`snapshot.go`：`SnapshotBackend` 接口 `Probe/Head/FetchAll/StoreAll…`；`remoteSnapshotBackend` 统一引擎，远端布局 `basePath/.sync-salt(hex)` + 每文件一个密文 + `manifest.json` 最后写作为提交点；`SnapshotInfo{Version（每次上传为 RFC3339Nano+随机，不能重复）, FileHashes（规范化明文 hash）}`；三方合并：git 用 history，snapshot 用 `FileHashes` + `SyncConfig.LastSyncedHash`。
- `crypto.go`：sync 层整文件 AES 加密；`PasswordStore` 最小接口只暴露 `Unlocked() bool`，锁定则拒绝同步。另有 `keychain.go`、`fs.go`（RemoteFS 抽象）、`sync_config.go`、`configure_remote.go`；`NewSyncServiceAsync` 异步初始化并返回 `Ready()` channel。

**意义**：「接口定义在消费方、实现放在被同步的数据包」是很好的解耦；「manifest 最后写作为提交点」与「明文 hash 三方合并」对 TeraDeck 做多端配置同步（若做）可复用。一期可不做同步，但 store 的「导出明文/导入明文（BlobName）」接口值得先留出。

## 7. 其他值得注意的工程实践

- **AI/MCP**：`ai` 包含 copilot/siwc OAuth、MCP server（Streamable HTTP loopback，默认端口 61207；bearer token 只存 SHA-256；审批对话框默认超时 110s、默认同步超时 20s、硬超时 5min、输出上限 64KB；`Env` 注入函数避免 mcp 依赖 session；`Registry` 统一前台作业）。`mcpclient` 为客户端。
- **容器/K8s**：`container`（docker/podman/nerdctl/WSLC，runner 可为 local/ssh）、`k8s`。
- **杂项工具包**：`firewall`、`netscan`、`packetcap`、`platform`、`localsrv`（本地 HTTP/TFTP/SSH/FTP 临时服务，Manager 带 cancel/auto-stop）、`recorder`（asciinema cast v2 录制，`<home>/Documents/uniTerm/records/<sessionId>_<unixTs>.cast`）、`update`、`webproxy`、`utils`（apperr/commandlimit/path/tempdir）、`log`（文件日志，平台分离）、`importer`（从 MobaXterm/Xshell/WindTerm/SecureCRT/FinalShell/DBeaver/Navicat 等导入）。
- **Server policy**：见第 2 节；`serverpolicy` 通过 Wails 方法过滤 + fail-closed 环境变量策略，使同一个二进制可安全地以 headless server 方式暴露。

## 8. 前端结构与数据流（`frontend/src`）

- **状态（Pinia）**：
  - `tabStore.ts`（1017 行）：tabs/workspace——`Tab`、`WorkspaceTab`、`StartTab`、`TerminalTab`、`PanelLayout`、`LayoutNode`，`tabProgress`，拖动等。
  - `sessionStore.ts`（263 行）：`SessionData{id,status,remoteOS,remoteDistro,data:string[],seq,bytes}`；`MAX_CHUNKS=2000/TRIM_TO=1000`、`MAX_BYTES=256KB/MAX_BYTES_TO=192KB` 的前端环形裁剪；订阅事件 `session:status`/`session:data`。
  - `panelStore.ts`（270 行）：`panels Map`、`transferTasks`、`proxyAddrs`、`vncCaches`、`spiceCaches`。
- **服务/组件**：`services/agent.ts`（AI loop）、`llm.ts` 等；组件含 `BaseTerminal`、`DBTabContent`、`DBQueryEditor`、`DBResultGrid`、`DBTreePanel` 等；`composables/`、`types/`、`vendor/`。
- **数据流**：后端 `emit('session:data', …)` → `sessionStore` 累积分块（带上限裁剪）→ xterm 写入；输入 `SessionWrite` 回传；状态经 `session:status` 切换。

**评价**：xterm.js 跑在前端 + 前端自己裁剪缓冲，是 Web 技术栈下不得不做的；但 **`MAX_BYTES=256KB` 的裁剪会丢输出**，适合「纯展示」，不适合「需要完整滚动历史的终端」。TeraDeck 应在终端模型层保留完整回滚（如 motty 的 `internal/term` 5000 行回滚），UI 只渲染可见区；跨线程用有界通道（文本可丢旧、二进制不可丢）即可替代这套前端裁剪。

## 9. 可借鉴的 10 条模式（面向 TeraDeck）

1. **「服务层方法 = 用例」+ 事件推送**：App 层只做参数校验/转发，状态变更由后端 `emit` 给 UI 订阅；UI 不死盯返回值。
2. **统一 `ISession` 生命周期 + `Kind` 专用选项**：吸收其「会话状态机 + 回调 + Resize/Write」的统一接口，但配置拆成「共享核心 + `SshOptions`/`DbOptions`/`LocalOptions`」避免上帝结构体与字段误用。
3. **会话工厂注册表**：用 `ISessionFactoryRegistry`（`SessionKind → IFactory`）替代字符串 `switch`；新增终端/数据库/远程桌面类型只加注册项。
4. **有界队列 + 过载策略分离**：终端文本输出可 drop-oldest，二进制（zmodem/文件）无损背压；.NET 用有界 `Channel<T>` 分两类通道实现。
5. **代理/隧道对象复用 + 多跳链**：`Proxy`/`Tunnel` 独立存储、连接按 id 引用；`StartChain` 支持跳板链；`DialContextFunc` 注入让 SQL 驱动、SSH、远程桌面都走同一套 `ITransport`。
6. **已认证连接共享/通道克隆**：`sshClientRef` 引用计数 + `DuplicateSSHChannel`；`Identity` 可复用凭据（密码/密钥物化）。
7. **Provider + Dialect 两级数据库抽象 + 能力查询**（`GetCapabilities`）：compatible 产品挂已有 Provider 族；UI 由能力矩阵驱动；`SplitScript` + `ScriptResult`（失败行号/已执行数）。
8. **字段级加密清单 manifest + 原子写 + 损坏隔离**：`SecretFiles` 路径清单、明文 hash-skip、无加密器拒绝、tmp+fsync+rename、解析失败隔离 `.corrupt-<ts>`、解密失败不隔离；配合 `Status{Locked/KeychainLost/NeedsSetup/DecryptFailed}` 做引导 UI。
9. **凭据存储可替换**：`Keychain` 接口（OS keychain / 主密码 / 文件）；`Directory` + 模式元数据；为后续「便携模式」留口。
10. **消费方定义同步接口 + 提交点**：`SyncableStore` 定义在 sync 包；快照 `manifest.json` 最后写作为提交点、明文 hash 做三方合并——做多端同步时可直接复用。

**不建议照搬**：约 540 个 Wails 绑定方法的巨型 App 层（TeraDeck 应拆分模块、按领域暴露 ViewModel/服务）；`ConnectionConfig` 上帝结构体；字符串 `switch` 的 `SessionManager` 工厂；`Rows []map[string]any` 的结果模型；前端缓冲裁剪丢输出；把 RDP/VNC 协议实现放在 WASM（TeraDeck 走 .NET 原生协议后端 + 统一视图，同 motty 方向）；大量 `backend/*` 工具包的平铺组织（应按领域分组并对依赖方向设守卫）。

## 10. 与 TeraDeck 的映射（初步，详见 `docs/design.md`）

| uniTerm 概念 | TeraDeck 对应（.NET 11 / AWAUI） |
| --- | --- |
| `App` 绑定方法（`app_*.go`） | 领域服务（`TerminalService`/`DbService`/`SessionService`）由 ViewModel 调用；跨层状态经 `IEventBus` |
| `emit(...)` 事件 | `IEventBus` 强类型事件（连接变更、会话状态、数据到达、传输进度、同步冲突、存储就绪） |
| `SessionManager` 字符串 switch | `ISessionFactoryRegistry`（`SessionKind` → 工厂），`SessionManager` 只管生命周期 |
| `Session` 接口 | `ISession`（`Status`/`ConnectAsync`/`DisconnectAsync`/`Resize`/`WriteAsync`/输出事件/二进制事件/`Info`） |
| `baseSession` 异步 emit 队列 | `SessionOutputPump`：有界 `Channel`（文本 drop-oldest / 二进制 wait），批量合并 16ms 级刷新 |
| `ConnectionConfig` + `Proxy`/`Tunnel` | `ConnectionProfile`（核心）+ per-Kind 选项对象；`ProxyProfile`/`TunnelProfile` 独立存储按 id 引用 |
| `SSHSession`/`LocalSession`/`WSLSession` 等 | `SshBackend`/`LocalShellBackend`(ConPTY)/`WslBackend`/`TelnetBackend`/`SerialBackend`… 实现 `ITerminalBackend` |
| `RDPSession`/`VNCSession`（代理+WASM） | 一期不做；预留 `IRemoteDesktopBackend`（协议在 .NET 侧，参考 motty `desktop.Session`） |
| `database.Provider` / `Dialect` | `IDatabaseDriver`（Descriptor + DSN + 元数据 + 执行）与 `ISqlDialect`（引用/分页/占位/DDL 模板/能力） |
| `QueryResult`（`Rows map`） | `QueryResult`（`Columns` + 强类型行 + `HasMore`/游标 + 耗时 + 消息） |
| `backend/store` 加密清单 + `credentials` | `ConfigStore`（JSON 原子写 + `SecretPath` 清单 + hash-skip）+ `SecretStore`（DPAPI/主密码 + `enc:v1:` 字段格式） |
| `backend/sync` | 一期可选；预留 `IConfigSyncTarget`（接口定义在同步包） |
| `ai`/MCP 事件 | 一期不做；`IEventBus` + 审批/超时语义可参考其默认值 |

