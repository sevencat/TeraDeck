# TeraDeck 架构设计（.NET 11 + AwAUI / AOT）

> 状态：设计草案（尚未搭建工程、尚未写代码）。
> 目标：做一个类似 uniTerm 的工具，同时支持**终端**（SSH / 本地 Shell / WSL）与**数据库**（MySQL / SQLite / PostgreSQL 优先），后续可扩展到文件传输与 VNC / RDP 等远程连接。
> 约束：.NET 11 + **AwAUI**（纯 C# 跨平台自绘 UI 引擎，非 Avalonia），必须支持 **NativeAOT**；架构要容易扩展（新增一种数据库或远程连接容易）；**日志从简**；界面采用 **Quasar CSS 风格**。
> 参考研究：`docs/ref-dbx-architecture.md`、`docs/ref-motty-architecture.md`、`docs/ref-uniterm-architecture.md`。
> 本文事实来源：AwAUI 官方文档与样例（v0.2.x，`github.com/AwAUI/AwAUI` 的 `docs/getting-started.md`、`docs/awaui-syntax.md`、`docs/mvvm-and-state.md`、`docs/css-and-tailwind.md`、`docs/high-performance-components.md`、`samples/HelloWorld`、`samples/WorkspaceApp`）。标注「推断」的为未验证内容。

## 1. 设计目标与非目标

### 1.1 目标

| 编号 | 目标 | 可验证标准 |
| --- | --- | --- |
| G1 | 终端与数据库在同一个工作台中并存 | 同一标签栏内可同时打开 SSH 终端标签与数据库标签，并可分屏 |
| G2 | 新增一种连接类型不改 UI 框架代码 | 新增数据库驱动 = 实现 `IDatabaseDriver` + 一个 `ITeraDeckModule` 注册；新增终端 = 实现 `ITerminalBackend` + 一个 `ITeraDeckModule` 注册 |
| G3 | NativeAOT 可发布单文件且体积可控 | `dotnet publish -c Release -r win-x64 -p:PublishAot=true` 成功；无反射绑定、无动态代码生成 |
| G4 | 后端逻辑与 UI 引擎解耦 | `TeraDeck.Core` 不引用 AwAUI 程序集，可在 Headless 下单元测试 |
| G5 | 界面风格统一 | 全部界面使用同一套 CSS 设计令牌（Quasar 语义），不散落硬编码颜色 |
| G6 | 日志从简 | 单一 `ILogger` 封装，默认仅写一个本地文件，级别可调，不引入日志框架依赖树 |

### 1.2 非目标（一期不做，但架构留口）

- 远程桌面（RDP / VNC / SPICE）：只预留 `IRemoteDesktopBackend` 接口与 `"remote.vnc"` / `"remote.rdp"` 等 Kind 占位。
- 多租户 Web Gateway / headless server build：不做；保持「Core 与 UI 壳无关」即可将来复用。
- 云同步、AI Agent/MCP、容器/K8s、文件传输（SFTP 等）一期不做。
- 跨平台移动端 / WebAssembly：AwAUI 支持，但 TeraDeck 一期只交付 Windows 桌面（Linux/macOS 保持可编译）。

### 1.3 关键架构决策（ADR 摘要）

| # | 决策 | 理由 | 备选与放弃原因 |
| --- | --- | --- | --- |
| D1 | UI 用 AwAUI，不用 Avalonia | 用户明确要求；AwAUI 纯 C#、零 XAML、CSS 布局、AOT 友好 | Avalonia：XAML + AOT 体积/反射风险 |
| D2 | 服务层 + 响应式 Store 驱动 UI，不用 MVVM 强绑定 | AwAUI 有 `State<T>`/`ReactiveStore`/`ProvideStore`，零反射 AOT 安全 | `AwAUI.Mvvm` 的 `ObservableObject` 保留为兼容层，主路径用细粒度响应式 |
| D3 | 一个 `ISession` 统一终端/数据库生命周期 | 吸收 uniTerm 经验，前端一套会话列表/状态/事件 | 按类型各自模型：会话管理代码重复 |
| D4 | 配置用「核心字段 + Kind 专用选项对象」 | 避免 uniTerm 的 `ConnectionConfig` 上帝结构体 | 单一扁平结构体：可选字段爆炸、误填无校验 |
| D5 | 传输层可组合（`ITransport`） | SSH 隧道/代理可叠加在数据库与终端上 | 每个协议自带隧道：重复且难测 |
| D6 | 数据库用 `IDatabaseDriver` + `ISqlDialect` 两级 | 兼容产品（TiDB/Doris/Kingbase）复用驱动族只覆盖方言/能力 | 每种库一个驱动：组合爆炸 |
| D7 | 终端后端用 `ITerminalBackend` 窄接口 | SSH/Local/WSL/Telnet/Serial 同构 | 只在 UI 层写终端：无法复用、难测 |
| D8 | 明文不落盘：字段级加密 + 无加密器拒绝保存 | 凭据安全，fail-closed | 整文件加密：密钥轮换与部分读写困难 |
| D9 | 模块化注册（Module/Plugin，类 ASP.NET `IServiceCollection` 思路的轻量自研容器），不依赖 `Microsoft.Extensions.DependencyInjection` 包 | 每个功能/插件是一个 `ITeraDeckModule` 实现，负责注册自己的服务、驱动、终端后端、会话工厂、设置项；组合根只按依赖顺序调用 `Configure(services)`，新增数据库/终端 = 新增模块 + 一行注册，Core 聚焦 G2 | MS DI 容器：AOT 下可用但引入抽象与启动成本；反射扫描插件（`Assembly.GetTypes`）：AOT 禁止、易破坏裁剪。模块列表由组合根静态列出，零反射 |
| D10 | 单进程桌面应用，无远程 API 层 | 缩小攻击面 | 远程/Web 一期不做 |

## 2. 技术选型（事实 vs 待验证）

| 项 | 选择 | 说明 / 验证状态 |
| --- | --- | --- |
| 运行时 | .NET 11 | AwAUI 目标运行时 .NET 10–11；仓库用 .NET SDK 11（`global.json`） |
| UI | AwAUI v0.2.x 元包 `AwAUI`（核心运行时 + 默认渲染器 + 文本栈 + 标准控件 + Fluent 主题） | 需要 `AwAUI.Markup`（`.awaui` 编译）与平台包（样例走 `AwAUI.Desktop` 平台检测 `UsePlatformDetect()`；准确包名与版本待第 14 节验证） |
| UI 组件栈 | **Stack A（`AwAUI.Controls` + `AwAUI.Themes.Fluent`）+ 自建 Quasar CSS 令牌**；按需 `AwAUI.Controls.DataGrid`、`AwAUI.Icons.Lucide` | Shadcn/Tailwind 是 Stack B；TeraDeck 不直接引 Tailwind，用标准 CSS 实现 Quasar 风格 |
| CSS | 标准 CSS（`AwAUI.Css`：Flex/Grid/Block/Table、`--var` 变量、`@layer`、`@media`） | `.awaui` 内 `<style>` / `<style scoped>` / `<style global>`；项目级 `AwAUIGlobalStylesheet` |
| 状态 | `State<T>` / `Computed<T>` / `ReactiveStore` / `Stores.Register` / `ProvideStore` / `UseStore` | 零反射、AOT 安全 |
| 终端模拟 | 自研 `TeraDeck.Terminal`（参考 motty `internal/term` 的屏幕模型） | 需处理：256 色/真彩、备用屏、回滚、宽字符、鼠标上报、OSC7 cwd、OSC133 提示符标记 |
| 传输/Shell | SSH：**待选型**（候选：`SSH.NET`，纯托管、AOT 友好性需验证）；本地：Windows ConPTY（`CreatePseudoConsole` P/Invoke 或 `Microsoft.Windows.Console.ConPTY` 包）+ Unix pty（`openpty`/`forkpty` P/Invoke）；WSL：`wsl.exe` | 全部为「待验证」项，见第 14 节 |
| 数据库驱动 | SQLite：`Microsoft.Data.Sqlite`（含 `SQLitePCLRaw` 原生包）或纯托管 `SQLitePCLRaw.bundle_e_sqlite3`；MySQL：`MySqlConnector`；PostgreSQL：`Npgsql` | 均需验证 AOT 裁剪警告（非反射元数据、`DbProviderFactories` 运行时注册）；**同一套 `Microsoft.Data.Sqlite` 也用于 §7 的 `config.db` 配置库** |
| JSON | `System.Text.Json` 源生成（`JsonSerializerContext`） | AOT 必须用源生成，禁止反射序列化 |
| 日志 | 自研 `ILog`：写单文件 + 控制台（DEBUG），级别可调，不依赖第三方日志框架 | 满足「日志从简」 |

## 3. 仓库与工程结构

```text
TeraDeck/
├─ Directory.Build.props           # LangVersion、可空、ImplicitUsings、TreatWarningsAsErrors、AOT 相关开关
├─ global.json                     # .NET SDK 11 pin（项目尚未有，M0 时新建）
├─ src/
│  ├─ TeraDeck.Core/               # 领域模型 + 接口 + 服务实现（不引用 AwAUI）
│  │  ├─ Models/                   # ConnectionProfile、WorkspaceLayout、QueryResult、SessionInfo、SecretPath…
│  │  ├─ Transport/                # ITransport、DirectTransport、ProxyTransport、SshTunnelTransport、TunnelChain
│  │  ├─ Terminal/                 # TerminalEmulator（屏幕模型）、TerminalBuffer、OscParser、TerminalOptions（可在 Core 或独立 TeraDeck.Terminal 程序集中）
│  │  ├─ Connections/
│  │  │  ├─ Sessions/              # ISession、ISessionFactoryRegistry、SessionOutputPump
│  │  │  ├─ Terminals/             # ITerminalBackend、SshBackend、LocalShellBackend、WslBackend、TelnetBackend
│  │  │  └─ RemoteDesktop/         # IRemoteDesktopBackend（占位）
│  │  ├─ Database/                 # IDatabaseDriver、ISqlDialect、DriverRegistry、QueryExecutor、ScriptSplitter
│  │  │  ├─ Sqlite/                # SqliteDriver、SqliteDialect
│  │  │  ├─ MySql/                 # MySqlDriver、MySqlDialect
│  │  │  └─ PostgreSql/            # 后续
│  │  ├─ Auth/                     # SshAuth、HostKeyPolicy、KnownHosts、IdentityMaterializer
│  │  ├─ Storage/                  # ConfigDb（SQLite）、Migrations、ConfigStore<T>、SecretStore、SecretFieldManifest
│  │  ├─ Modules/                  # ITeraDeckModule、IServiceRegistry、ModuleHost、ModuleCatalog
│  │  ├─ Events/                   # IEventBus、强类型事件记录
│  │  └─ Logging/                  # ILog、FileLog、NullLog
│  ├─ TeraDeck.App/                # UI 壳 + 组合根 + ViewModel/Stores（引用 Core + AwAUI）
│  │  ├─ Program.cs                # AwAppBuilder.Create().UsePlatformDetect()...
│  │  ├─ AppModule.cs              # App 层模块：注册 Stores/命令/UI 服务
│  │  ├─ App.awaui / App.awaui.cs  # 根组件：主窗口壳（自定义标题栏、侧边栏、标签栏、内容区）
│  │  ├─ Stores/                   # WorkspaceStore、SessionStore、ConnectionStore、SettingsStore…（ReactiveStore）
│  │  ├─ Views/                    # *.awaui 组件：TerminalTabView、DbTabView、ConnectionEditor、ResultGrid、ObjectTree…
│  │  ├─ Styles/                   # quasar.css（设计令牌 :root 浅色 + .td-dark 覆盖）
│  │  └─ Services/                 # UI 侧适配：Dispatcher 封装、Session→View 映射
│  └─ TeraDeck.Platform/           # 可选：平台细节（ConPTY、pty、DPAPI/keyring）
├─ tests/
│  ├─ TeraDeck.Core.Tests/         # 单元测试（无 UI、无网络）
│  ├─ TeraDeck.Terminal.Tests/     # 屏幕模型/解析器测试 + 黄金 screen 快照
│  └─ TeraDeck.Integration.Tests/  # 可选：SQLite 内存库、本地 shell 真进程（标记 Category 便于 CI 跳过）
└─ docs/                           # 本设计文档 + 三份 ref 研究
```

**依赖方向**：`TeraDeck.App → TeraDeck.Core`、`TeraDeck.App → AwAUI.*`、`TeraDeck.Core → 不依赖 AwAUI`、`TeraDeck.Core → 驱动/SDK 包`。用一个简单的架构测试（在 `TeraDeck.Core.Tests` 中反射检查引用或直接检查 `.csproj`）守住「Core 不引用 AwAUI」。

**为什么 Core 不引用 AwAUI**：AwAUI 提供 `AwAUI.Headless` 可无窗口渲染/测试，但 UI 组件仍需在 App 层。Core 保持纯逻辑，Headless 测试只用于 App 层视图。**注意**：AwAUI 的 `State<T>` 是 UI 层的响应式原语；Core 的服务接口使用普通 `event` / `IAsyncEnumerable` / `Task`，由 App 层 Store 桥接为 `State<T>`。这样 Core 不绑定任何 UI 框架（含 AwAUI），将来若换 UI 引擎也不用改 Core。

**配置存储**：`config.db` 单一 SQLite 文件 + `(kind,id,stamp,deleted,payload)` 记录模型，秘密字段加密后存入 `payload`（详见 §7）。

**并行/分屏布局的核心数据结构**：`WorkspaceLayout`（纯 Core 模型）——`TabId → LayoutNode` 树（`Leaf(PaneId)` / `Split(Axis, Ratio, First, Second)`），Pane 只引用 `SessionId`，与 motty 的 `Layout/Deck` 同构。

## 4. 核心领域模型

### 4.1 统一配置模型：`ConnectionProfile` 信封 + per-Kind 选项

**决策**：不用 uniTerm 式上帝结构体。采用 `dbx` 的「强类型核心字段 + 可扩展字段」与「壳 + 类型化 Payload」之间取平衡：

```csharp
public sealed record ConnectionProfile
{
    public required string Id { get; init; }
    public required string Kind { get; init; }           // 稳定字符串 id："ssh" / "local.shell" / "wsl" / "telnet" / "db.mysql" / "db.sqlite" ...
    public required string Name { get; init; }
    public string? GroupId { get; init; }
    public string? ProxyId { get; init; }
    public string? TunnelId { get; init; }
    public string? IdentityId { get; init; }             // 可复用凭据引用（密码/密钥不进入 profile）
    public ConnectionOptions Options { get; init; } = new();   // 具体类型（见下）
}

public abstract record ConnectionOptions;
public sealed record SshOptions : ConnectionOptions
{
    public string Host { get; init; } = ""; public int Port { get; init; } = 22; public string User { get; init; } = "";
    public SshAuthKind Auth { get; init; } = SshAuthKind.Password;
    public string? KeyPath { get; init; }
    public bool TotpEnabled { get; init; }
    public string? PostLoginScript { get; init; }
    public IReadOnlyList<SshExpectStep>? PostLoginExpect { get; init; }
    public string? Encoding { get; init; }               // utf-8 / gbk …
    public int KeepAliveSeconds { get; init; } = 90;
    public SshAlgorithmMode AlgorithmMode { get; init; } = SshAlgorithmMode.Compatible;
}
public sealed record LocalShellOptions : ConnectionOptions
{
    public string? ShellPath { get; init; }              // 空 = 系统默认
    public IReadOnlyList<string>? Args { get; init; }
    public string? WorkingDir { get; init; }
    public string? WslDistro { get; init; }              // 非空即 WSL 模式（伪 Shell 名 wsl:<distro>）
}
public sealed record DbOptions : ConnectionOptions
{
    public string? Host { get; init; } public int Port { get; init; } public string? User { get; init; }
    public string? Database { get; init; } public string? FilePath { get; init; }   // SQLite 文件
    public string? SslMode { get; init; }
    public IReadOnlyDictionary<string, string> Params { get; init; } = new Dictionary<string, string>(); // 驱动专属参数
}
```

**序列化**：`System.Text.Json` 源生成，`[JsonPolymorphic]`（.NET 7+ 支持 AOT）+ `[JsonDerivedType(typeof(SshOptions), "ssh")]` 等；每个 Kind 有稳定判别字符串，写入 `config.db` 的 `items.payload` 后向前兼容（未知字段忽略）。`ConnectionProfile.Kind`（业务用）与多态判别符（序列化用）保持一致，二者都写进 JSON。

**要点**：
- **凭据不进 profile**：`IdentityId` 引用 `IdentityStore`；一次性输入（主密码、OTP）只在内存中。
- **`Kind` 是稳定字符串 id**（如 `"ssh"`、`"db.mysql"`、`"local.shell"`），而不是枚举的整数值——新增类型无需改 UI，也便于外部配置导入。
- **`ConnectionTypeDescriptor` 静态表**（参考 dbx 描述符）：`Id`、`DisplayName`、`DefaultPort`、`OptionsType`（或工厂）、`Capabilities`（是否支持 SQL、是否可浏览对象、是否终端、是否远程桌面…）、`FormKind`（编辑器表单类别）。UI 用它生成连接编辑器与决定标签页类型。
- `HostKeyPolicy`、`KnownHosts` 不放在 profile 中，单独在设置里。

### 4.2 会话（`ISession`）

吸收 uniTerm「统一生命周期 + 状态事件」与 motty「传输、终端状态、展示三者分离」：

```csharp
public interface ISession : IAsyncDisposable
{
    string Id { get; }
    string Kind { get; }                 // 与 ConnectionProfile.Kind 一致
    string Title { get; set; }
    SessionStatus Status { get; }        // Disconnected / Connecting / Connected / Error
    event Action<SessionStatus>? StatusChanged;
    Task ConnectAsync(CancellationToken ct);
    Task DisconnectAsync();
}

// 数据库会话按能力拆分接口（推荐最终形态，详见 4.4.1）：
public interface IDatabaseSession : ISession
{
    IDbConnectionHandle Handle { get; }
}

// 终端是会话的一种能力（用接口分离，避免把 Resize/Write 塞进数据库会话）
public interface ITerminalSession : ISession
{
    ITerminalBackend Backend { get; }
    TerminalEmulator Emulator { get; }          // 屏幕模型对 UI 可读（见 5.3）
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
    Task ResizeAsync(int cols, int rows, int pixelW = 0, int pixelH = 0);
}
```

- `SessionManager`：`Dictionary<string, SessionEntry>` 保护；`ConnectAsync(profileId)` 通过 `ISessionFactoryRegistry` 找工厂：`Ssh → SshTerminalSession`、`LocalShell/Wsl → LocalShellSession`、`DbMySql → MySqlDatabaseSession` 等；工厂内部再决定终端后端/数据库驱动。
- **工厂注册表**（替代 uniTerm 的字符串 `switch`）：

```csharp
public interface ISessionFactory
{
    string Kind { get; }
    Task<ISession> CreateAsync(ConnectionProfile profile, SessionDeps deps, CancellationToken ct);
}
public sealed class SessionFactoryRegistry
{
    readonly Dictionary<string, ISessionFactory> _factories = new(StringComparer.OrdinalIgnoreCase);
    public void Register(ISessionFactory f) => _factories[f.Kind] = f;
    public ISessionFactory? Resolve(string kind) => _factories.TryGetValue(kind, out var f) ? f : null;
}
```

- **`SessionDeps`** 是一小组依赖：`ITransportFactory`、`ISecretStore`、`IEventBus`、`ILog`、`IEndpointResolver`（代理/隧道解析）。
- **保持「数据库也实现 `ISession`」**（便于统一会话列表与状态栏），但 `Resize/Write` 只在 `ITerminalSession` 上；即按能力拆分接口，而不是 uniTerm 那种所有类型都暴露 `Write` 的全体接口。

### 4.3 传输层（`ITransport`）

统一「直连 / 代理 / SSH 隧道 / 隧道链」，所有连接类型（终端、数据库）的底层字节流都走它：

```csharp
public interface ITransport : IAsyncDisposable
{
    ValueTask<Stream> OpenStreamAsync(Endpoint target, TransportOptions options, CancellationToken ct);
    string Describe();   // 日志/状态栏用（如 "ssh:jump1 -> tcp:db.internal:3306"）
}
public interface ITransportFactory { ITransport Create(TransportSpec spec); }
```

- `TransportSpec`：`Direct` / `HttpProxy` / `Socks5Proxy` / `SshTunnel(chained profiles)`
- 隧道链：参考 uniterm `StartChain([]ConnectionConfig, targetHost, targetPort, upstream)`；TeraDeck 用 `TunnelChainBuilder`，每一跳都是 `(ConnectionProfile, Endpoint)`，并在第一次打开后**复用已认证的 SSH 客户端**（参考 motty `Share()` / uniterm `sshClientRef`）给多条流使用。
- **数据库接传输层**：`DbConnection` 构造时传入返回 `Stream`/`DbConnection` 的自定义 `DbDataSource` 或驱动支持的 `Stream` 工厂（Npgsql 有 `RemoteCertificateValidationCallback` + `GssEncryptionMode`，需用其连接器工厂的 `Opened` 钩子/`DbConnectionFactory`；MySqlConnector 通过 `MySqlConnection` + `MySqlConnectionStringBuilder` + 自定义 `Stream` 重载或 `IStream` 池实现——**具体注入点需验证**，验证前实现只支持直连 + SSH 本地 `Direct` 端口转发模式（通过 `Tunnel` 开本地环回端口 + 驱动连 `127.0.0.1:localPort`，这是所有驱动都支持的通用做法，见 §6.3）。

### 4.4 数据库抽象

#### 4.4.1 `IDatabaseDriver`：连接、元数据、执行

```csharp
public interface IDatabaseDriver
{
    ConnectionTypeDescriptor Descriptor { get; }      // kind, label, default port, capabilities
    ISqlDialect Dialect { get; }
    Task<IDbConnectionHandle> ConnectAsync(DbConnectRequest request, CancellationToken ct);
}

public sealed record DbConnectRequest(
    DbOptions Options, string? Password, string? SshConnectString /* or ITransportEndpoint */, TimeSpan ConnectTimeout);

public interface IDbConnectionHandle : IAsyncDisposable
{
    bool IsOpen { get; }
    Task<bool> PingAsync(CancellationToken ct);
    Task<ServerInfo> GetServerInfoAsync(CancellationToken ct);
    Task<IReadOnlyList<DatabaseInfo>> GetDatabasesAsync(CancellationToken ct);
    Task<IReadOnlyList<SchemaInfo>> GetSchemasAsync(string? db, CancellationToken ct);
    Task<IReadOnlyList<TableInfo>> GetTablesAsync(string? db, string? schema, CancellationToken ct);
    Task<TableSchema> GetTableSchemaAsync(TableRef table, CancellationToken ct);
    Task<QueryResult> QueryAsync(QueryRequest req, CancellationToken ct);
    Task<QueryResult> ExecuteStatementAsync(QueryRequest req, CancellationToken ct);
    Task<ScriptResult> ExecuteScriptAsync(string sql, CancellationToken ct);
    Task<TablePage> BrowseTableAsync(TableRef table, BrowseOptions options, CancellationToken ct);
    Task<PagedMeta> GetTablePageAsync(TableRef table, int limit, int offset, CancellationToken ct);
    Task UpdateRowAsync(TableRef table, RowIdentity row, IReadOnlyDictionary<string,object?> values, CancellationToken ct);
    Task InsertRowAsync(TableRef table, IReadOnlyDictionary<string,object?> values, CancellationToken ct);
    Task DeleteRowAsync(TableRef table, RowIdentity row, CancellationToken ct);
    Task<DumpFile> DumpTableAsync(TableRef table, CancellationToken ct);
    Task DdlAsync(DdlRequest request, CancellationToken ct);
}
```

> 说明：上面的接口偏「宽」，但这是**连接能力矩阵**的实际形状（参考 dbx 的元数据/编辑/Dump）。一期实现 `QueryAsync`/`ExecuteStatementAsync`/元数据读取/`BrowseTableAsync`；其余方法在接口上可以默认抛 `NotSupportedException` 的扩展方法或放到可选接口（C# 8 默认接口实现 + AOT 没问题）。**推荐**用多个窄接口 + `IDbConnectionHandle` 继承它们：
> - `IDbConnectionHandle : IDisposable`
> - `IQueryExecutor`（`QueryAsync`/`ExecuteStatementAsync`/`ExecuteScriptAsync`）
> - `IMetadataProvider`（`GetDatabases/Schemas/Tables/GetTableSchema/GetTablePage`）
> - `ITableDataEditor`（`BrowseTableAsync/InsertRowAsync/UpdateRowAsync/DeleteRowAsync`）
> - `IDdlExecutor`（`DdlAsync`）
> - `IDumpProvider`（`DumpTableAsync`）
> 这样 MySQL 驱动一期只实现前三类，SQLite 实现全量；能力表决定 UI 是否显示「编辑数据」按钮（参考 dbx/uniterm 能力矩阵）。

`IDbConnectionHandle` 内部封装 `System.Data.Common.DbConnection`（`DbConnection` 的 `@params`/`Command` 直接操作或使用驱动私有 API）。**AOT 要求**：`DbConnection` 与各驱动必须通过源生成/静态注册工作——`DbProviderFactories` 的反射注册机制不用；直接用具体类型 `new MySqlConnection(...)`、`new SqliteConnection(...)`、`new NpgsqlConnection(...)`，驱动由 `TeraDeck.Core.Database.MySql` 等程序集静态引用（增加一个数据库 = 新增一个程序集 + 一行 `Stores.Register` 工厂，AOT 裁剪天然知道存活代码）。

#### 4.4.2 `ISqlDialect`：SQL 拼装 + 能力

```csharp
public interface ISqlDialect
{
    string Name { get; }
    string QuoteIdentifier(string id);                       // `name` / "name"
    string QualifyTable(string? db, string? schema, string table);
    string Placeholder(int index);                           // @p0 / ? / $1
    string BuildDefaultTableQuery(TableRef t, int limit);
    string BuildPagedTableQuery(TableRef t, int limit, int offset, string? orderBy, bool descending);
    string BuildInsert(TableRef t, IReadOnlyList<string> cols);
    string BuildUpdate(TableRef t, IReadOnlyList<string> keyCols, IReadOnlyList<string> setCols);
    string BuildDelete(TableRef t, IReadOnlyList<string> keyCols);
    string? BuildPingQuery { get; }                          // SELECT 1 / …
    SqlCapabilities Capabilities { get; }                    // supportsSchemas, supportsMultipleStatements, supportsDelimiter…
}
```

- 方言与驱动分离：`MySqlDialect`/`PostgreSqlDialect`/`SqliteDialect`；兼容产品如 TiDB/Doris 可复用 `MySqlDialect` 并覆盖 `Capabilities`。
- `ScriptSplitter`：按 `;` / 自定义 `DELIMITER`（MySQL 存储过程）拆分，逐条执行并记录 `ScriptResult{Executed, FailedLine, FailedSql, Error, AffectedTotal}`（参考 uniterm）。
- **结果集模型**（参考 dbx 而非 uniterm）：

```csharp
public sealed record QueryResult
{
    public required IReadOnlyList<QueryColumn> Columns { get; init; } // Name, DbTypeName, IsNullable
    public required IReadOnlyList<QueryRow> Rows { get; init; }       // QueryRow: ReadOnlyMemory<object?> 或 ImmutableArray<object?>
    public long AffectedRows { get; init; }
    public TimeSpan Elapsed { get; init; }
    public bool HasMore { get; init; }
    public string? CursorSessionId { get; init; }
    public IReadOnlyList<QueryMessage> Messages { get; init; } = [];   // 服务端 warning/notice
    public IReadOnlyList<LargeValueCell> DeferredLargeValues { get; init; } = [];
}
public sealed record QueryRow(object?[] Values, RowIdentity? Identity); // 行定位键用于数据编辑
```

- 取消：`CancellationToken` → 底层 `DbCommand.Cancel()`；UI 提供「取消查询」按钮。
- 超时：默认 `queryTimeout=30s`、`scriptTimeout=10min`，可按连接覆盖（参考 uniterm 默认值）。

#### 4.4.3 驱动注册与发现

`DriverRegistry`：静态 `Register(IDatabaseDriver)`（组合根里对内置驱动各一行）+ `Resolve(kind)`。**不扫描程序集/不用反射**。新增 MySQL 兼容产品：`new MySqlDriver(new TiDbDialect())` 注册即可；新增全新驱动家族：新增 `TeraDeck.Core.Database.Xxx` 程序集并注册。

### 4.5 认证与主机密钥

- `SshAuth`：`Password` / `PrivateKey(keyPath, passphrase)` / `KeyboardInteractive` / `Agent`（后续）/ `TOTP`。凭据由 `ISecretStore` 按 `(profileId, field)` 取出，不持久化到 profile。
- `HostKeyPolicy`：首次连接需用户确认（`KnownHostsStore` 记录 host→key alg/fingerprint）；**密钥变化必须提示**，不静默接受；支持「一次性放行 TTL」策略（参考 uniterm `onceGrant`）与 known_hosts 文件导入导出（后续）。
- `IdentityStore`：可复用凭据（密码/密钥引用），`MaterializeIdentity(profile)` 解析出真正认证材料（参考 uniterm）。
- `HostKeyPolicy` 属 App/Core 服务，通过事件把「需要确认」推给 UI（类似 uniterm `hostKeyEmitter`）。

## 5. 终端子系统

### 5.1 终端后端接口

```csharp
public interface ITerminalBackend : IAsyncDisposable
{
    TerminalBackendInfo Info { get; }                          // Kind, RemoteOs, RemoteDistro, Encoding
    event Action<ReadOnlyMemory<byte>>? Output;                // 原始字节（来自网络/PTY）
    event Action<TerminalExit>? Exited;
    Task StartAsync(TerminalStartOptions options, CancellationToken ct);
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);
    Task ResizeAsync(TerminalSize size, CancellationToken ct);
    Task DisconnectAsync();
}
```

实现：
- `LocalShellBackend`：Windows 用 ConPTY（P/Invoke `CreatePseudoConsole`/`ResizePseudoConsole`/`ClosePseudoConsole`，或 `Microsoft.Windows.Console.ConPTY` NuGet）；Unix 用 `openpty`/`forkpty` P/Invoke。**Shell 发现**：候选表（pwsh/powershell/cmd/bash/WSL）逐项 `Path.Exists`，每类取首个；`WSL` 用 `wsl:<distro>` 伪 Shell 名（参考 motty `localshell`）。
- `SshBackend`：SSH.NET 连接 → `ShellStream`/Channel（**需验证** `SSH.NET` 的 AOT 兼容与键盘交互、隧道、代理支持；若不满足，备选自研基于 `System.Net.Sockets` 的 SSH 核心，但成本高，倾向先用 SSH.NET 并实测）。
- `TelnetBackend`：简单 TCP + IAC 协商（NAWS）。
- 终端会话的「解码」：`TerminalEmulator` 接收 UTF-8（或指定编码）字节流，流式解码器（处理多字节被截断的情况）+ `OSC 7` cwd、`OSC 133` 提示符标记。**编码转换**（GBK 等）一期暂不做，留编码字段与流式 decoder 接口。

### 5.2 屏幕模型（`TerminalEmulator`）

参考 motty `internal/term`：单元格矩阵（`Cell{ Rune/char, Foreground, Background, Attributes(粗体/下划线/反显/斜体/颜色位), Wide }`）、行回滚缓冲（默认 5000 行，可配置）、主/备用屏、光标、滚动区域、已解析的 CSI/ESC/OSC/DCS 状态机（用 `System.Buffers.OperationStatus` 风格的增量解析器，**零字符串分配**）、`Resize(cols, rows)` 重排（宽字符跨行处理）。

**渲染策略**：`TerminalEmulator` 只持有屏幕数据并提供「取一行/取可视区单元格」；AwAUI 侧用 `DrawingSurface`/自绘（`DrawingContext` 直接画运行/字符）或自建虚拟化 `Component` 渲染。**不逐 cell 建 DOM 节点**（5000×80 节点不行）。做法（参考 AwAUI `DrawingSurface` + 缓存 `DisplayList`）：
- 终端视图是一个 `DrawingSurface` 组件；它读取 emulator 的可视行（仅当前屏 + 回滚顶部一段）。
- 用 `GlyphRun`/`TextLayout` 或者最简的 `DrawText` 画每行；对「未变化行」缓存 `DisplayList`，只重画脏行（`InvalidateRect`）。AwAUI 的 `DrawingSurfaceElement.InvalidatePaint()` + `DisplayList` 缓存是文档提到的性能路径。
- **需验证**：AwAUI 是否暴露「等宽字体 + 单元格宽度」测量 API（`AwAUI.Text` 的 `TextLayout`/`GlyphRun`），用于精确对齐终端列宽和宽字符占两格；备用方案：按 measure 结果固定列宽，或仅支持等宽字体 + 计算字符宽度。

### 5.3 数据流与背压

- 后端读线程 → 解码 → 增量解析（`TerminalEmulator.Feed(ReadOnlySpan<byte>)`）→ **在 UI 线程外** 更新屏幕模型？否：屏幕模型需要与输入/渲染顺序一致，放在**UI 线程**做解析（或专用终端线程，渲染时加锁/快照）。考虑 .NET AwAUI 的组件 `Build()` 在 UI 线程执行，且 `DrawingSurface` 的 paint 在渲染线程/UI 线程（待验证）。**设计**：每会话一个专用泵 `TerminalOutputPump`：
  - 网络读出的字节先放入有界 `Channel<byte[]>`（容量 256，`DropOldest`——普通输出可丢；如启用 Zmodem/二进制模式则切 `Wait` 模式无损）。
  - UI 帧定时器（~16ms）或 `InvalidatePaint` 触发时，`pump.Drain()` 把队列中字节一次性喂给 `TerminalEmulator.Feed`，然后请求重绘受影响的区域。
  - 这与 uniTerm 的 `emitFlushInterval=16ms` + motty 的 `pumpBudget` 同思路，但把限流粒度改为「帧」。
- 输入：`ITerminalBackend.WriteAsync` 可直接调用（不经过终端模型），按键转字节在 View 层做映射（`TerminalKeyMapper`：普通字符、控制键、方向键、功能键、粘贴 bracketed paste）。
- 尺寸变化：`Resize` → `TerminalEmulator.Resize` → 后端 `ResizeAsync`（PTY/SSH window-change）。
- **文本选择/复制**：由 `TerminalEmulator` 提供 `GetLineText(y)`/`SelectRange`，AwAUI 用 `DrawingSurface` 自绘选中高亮（或布局一个绝对定位的半透明矩形）。

## 6. 数据库子系统

### 6.1 驱动实现（一期）

| 驱动 | 包 | 方言 | 备注 |
| --- | --- | --- | --- |
| SQLite | `Microsoft.Data.Sqlite`（含 `SQLitePCLRaw.bundle_e_sqlite3`） | `SqliteDialect`（`"name"`，`?` 占位，`LIMIT ? OFFSET ?`，无 schema/多库） | 本地文件；`file:` URI；只读连接支持；AOT：`SQLitePCLRaw` 需 native 库随单文件（bundle 自带，验证 publish 输出） |
| MySQL | `MySqlConnector` | `MySqlDialect`（`` `name` ``，`@p0`，`LIMIT ? OFFSET ?`，`INFORMATION_SCHEMA` 元数据） | 服务端 `SHOW DATABASES` 或 `INFORMATION_SCHEMA.SCHEMATA`；`DELIMITER` 拆分 |
| PostgreSQL（后续） | `Npgsql` | `PostgreSqlDialect`（`"name"`，`$1`，schema 层级） | — |

- **连接池**：一期直接用每个驱动自带的池（`DbConnection` 短连接/池化）；`DbConnectionHandle` 每次操作从 `IDbDataSource` 或连接字符串开连接（`SqliteDataSource` 的 `CreateConnection()` 是公开的无反射 API；MySqlConnector/Npgsql 用 `new MySqlConnection(cs)`）。后续若需多语句/事务/游标，再在句柄内持有长连接。
- **元数据查询**：各驱动自己写 SQL（`INFORMATION_SCHEMA` / `PRAGMA`），不依赖 `DbConnection.GetSchema()`（其实现可能反射，AOT 风险）。
- **参数化 & 标识安全**：`ISqlDialect.QuoteIdentifier` 转义反引号/双引号；参数值一律通过 `DbParameter` 传递（`@p0`/`?` 由方言决定）；避免字符串拼接。

### 6.2 SQL 执行流水线

```text
SqlEditor（.awaui）→ DbService.ExecuteAsync(sessionId, sqlText, ct)
  → ScriptSplitter.Split(sqlText, dialect)       // 单条 or 脚本
  → 语句类型识别（只读/写/DDL，可选）
  → 连接句柄.QueryAsync(req) 或 ExecuteStatementAsync(req)
  → QueryResult → DatabaseSessionStore.Result.Value = result  （State<QueryResult?>，UI 自动重渲染）
```

- 结果网格：使用 AwAUI `DataGrid`（`AwAUI.Controls.DataGrid` 含固定行高虚拟化、排序/选择/编辑）或自建虚拟化表格（若 DataGrid 的 AOT/性能/样式可控性不足）。**待验证**：DataGrid 的自定义样式（Quasar 风格）、单元格大文本截断显示/复制、NULL 区分显示。
- 大结果集：默认 `LIMIT 200`（可配置）浏览；`HasMore` 时显示「加载更多」；大值（>16KB）延迟加载（`DeferredLargeValues` + 点击展开）。
- 表数据浏览（`BrowseTableAsync`）通过方言分页 SQL 实现；Oracle/SQL Server 的分页包装留到对应的方言实现。
- 编辑数据（`ITableDataEditor`）：按主键生成 `UPDATE/DELETE/INSERT`（多行原子更新可选）；无主键表禁止编辑并提示。

### 6.3 SSH 隧道与数据库

通用做法（一期推荐）：**本地端口转发**。
1. `SshTunnelTransport.OpenStreamAsync(endpoint)` 在 SSH 连接上 `direct-tcpip` 通道；数据库驱动若不支持自定义 `Stream`，则用「本地环回监听端口」：`SshLocalForward`（监听 `127.0.0.1:随机端口`）→ 把该端口连接转发到远端 `target`（参考 uniterm `TunnelMode=TunnelLocal` 与 `TunnelService`）。
2. 驱动连接到 `127.0.0.1:<port>`，像普通直连一样工作。
3. 代理：HTTP/SOCKS 代理同理在传输层包装（`SshTunnel` 经代理建立）；所有连接由 `ITransportFactory` 组合。

> 这样可以保证「新增任意数据库驱动自动支持 SSH 跳板/代理」而无需驱动知道 `ITransport`。

### 6.4 数据库能力矩阵

`SqlCapabilities` / `ConnectionTypeDescriptor.Capabilities`：`supportsObjectsTree`、`supportsMultipleStatements`、`supportsTransactions`、`supportsDataEdit`、`supportsSchemas`、`supportsTableDump`、`isLocalFile`。UI 依据它们显示/禁用对应按钮与表单字段（如 SQLite 隐藏 host/port）。

## 7. 存储与凭据

### 7.1 配置库：单一 SQLite 文件（`config.db`）

**决策**：全部配置由 SQLite 管理（参考 motty `internal/configstore` 的单 SQLite 单文件方案），不再使用多个 JSON 文件。理由：提供事务（连接 + 其秘密字段原子提交）、schema 版本迁移、查询/排序（分组、最近连接）、无需自建 hash-skip/写锁与多文件同步；`Microsoft.Data.Sqlite` 已在选型内，不增加依赖。

```text
%APPDATA%\TeraDeck\  （或 $XDG_CONFIG_HOME/TeraDeck，macOS Application Support）
├─ config.db               # 配置库（SQLite，见下表）
├─ config.db.bak           # 迁移失败/损坏时的隔离副本（自动生成，非长期文件）
└─ logs/                   # teradeck.log（见 §9）
%LOCALAPPDATA%\TeraDeck\   # Windows 主密钥文件（DPAPI 保护），不与配置同目录同步
```

**记录模型**（沿用 motty 的 `(kind, id, stamp, deleted, payload)`，payload 为源生成 JSON 文本，`ConnectionProfile` 等复杂对象原样存取）：

| kind | id | payload 内容 |
| --- | --- | --- |
| `connection` | `profile.Id` | `ConnectionProfile` 信封 + per-Kind Options（秘密字段为 `enc:v1:` 密文，见 7.2） |
| `identity` | `identity.Id` | 可复用凭据元数据（id/name/type，秘密为密文） |
| `proxy` | `proxy.Id` | 代理配置（密码为密文） |
| `known_host` | `host:port` | 主机指纹 |
| `workspace` | `layout` | 上次打开的工作区布局/标签/分屏 |
| `setting` | 设置键（如 `logLevel`、`theme`） | 标量/小对象 |

- **表结构**：`meta(key TEXT PRIMARY KEY, value TEXT)`（`schema_version`、`app_version`）、`items(kind TEXT, id TEXT, stamp INTEGER, deleted INTEGER, payload TEXT, PRIMARY KEY(kind, id))`；`kind`/`id` 组合唯一。`stamp` 单调递增，用于排序与增量加载；删除为软删除（`deleted=1`，定期 vacuum 清理）。`MaxPayload` 1 MiB 上限防误写大对象。
- **连接与公开 API**：`IConfigDb`（打开/PRAGMA/事务）+ `ConfigStore<T>`（`Get/List/Put/Delete`，按 kind 封装）。`ConnectionStore` 在一个事务内完成「profile 字段 + 秘密字段加密后写入」；`Save` 前后 hash 相同则跳过（hash-skip）。
- **PRAGMA**：`journal_mode=DELETE`（回滚日志，不依赖 WAL 共享内存文件；motty 做法，便于备份/迁移与单文件语义）、`synchronous=FULL`、`foreign_keys=ON`、`busy_timeout=5000`；`PRAGMA user_version` 存 schema 版本。
- **迁移**：启动时按 `user_version` 顺序执行内置 `Migration[]`（`1→2→…`），每步在一个事务内完成；任一步失败：回滚事务、把 `config.db` 复制为 `config.db.bak.<ts>`（隔离），按策略从空库重建并写日志（或提示用户）。不允许降级打开未知的未来版本。
- **损坏隔离**：打开失败（`SQLITE_CORRUPT`/无法识别）时改名 `config.db.corrupt-<ts>` 并新建空库（`quarantineCorrupt`）；不覆盖旧文件。
- **权限**：Unix 上目录 0700、`config.db` 0600（创建时 `File.SetUnixFileMode`）；Windows 依赖用户 Profile ACL + DPAPI 保护密钥。
- **线程模型**：单个写连接（串行化，`lock` 内短事务），读可复用同连接（SQLite 连接非线程安全，全部经 `ConfigDb` 同步封装）；UI 线程不直接做长事务。
- **为什么不用 JSON**：JSON 时代依赖 uniterm 的 `atomicWriteFile`/`saveEncryptedFile`/`quarantineCorrupt`/`SecretFiles` 清单；SQLite 方案用事务 + 迁移替代前两者，秘密字段加密与清单逻辑保留（见 7.2），清单键改为 `(kind, id, 字段名)`。配置不再是可手工编辑的文本（`sqlite3` CLI 可读），换取一致性与可迁移性。

### 7.2 秘密存储（`ISecretStore`）

- **加密**：字段级 AES-256-GCM；密文格式 `enc:v1:<base64(nonce)>:<base64(ciphertext)>`（AOT 友好，自行实现或用 `AesGcm` 类）。
- **主密钥**：
  - Windows：DPAPI（`ProtectedData.Protect`，`CurrentUser` 作用域）保护一个随机 256-bit 主密钥，存在 `%LOCALAPPDATA%\TeraDeck\master.key.dpapi`；或用主密码派生（PBKDF2-HMAC-SHA256，≥600k 迭代，盐存 `config.db` 的 `meta` 表）。
  - 一期用 DPAPI，便携/跨平台后续加主密码模式。
  - **Linux/macOS**：P/Invoke `libsecret`/`Keychain Services`（后续）；一期可退化为受主密码保护的密钥文件。
- **fail-closed**：若主密钥不可用/解密失败，**拒绝保存新秘密**（不写明文），并暴露 `SecretStoreStatus`（`Locked`/`KeychainLost`/`DecryptFailed`/`NeedsSetup`）引导 UI（参考 uniterm `credentials.Store.Status`）。
- **秘密清单**（`SecretFieldManifest`）：`(kind, id, 字段名)`，如 `("connection", *, "password")`、`("identity", *, "keyPassphrase")`、`("proxy", *, "password")`；`ConfigStore` 保存前按清单把对应字段加密为 `enc:v1:` 密文（字段仍是 JSON 字符串属性），读取时解密后再还原到强类型对象；其余字段在 `items.payload` 中保持明文可读（便于迁移/调试）。清单是校验用的白名单：未知 Kind 的秘密字段若未被清单覆盖则记录告警。
- **自动锁定**：可选（空闲 N 分钟后清空内存中的密钥与已解密凭据）。

### 7.3 主密码 / 一次性输入

- 认证时「密码/口令/OTP」由 UI 弹窗询问（`IPromptService`），结果为 `SecureString`/`char[]`，用完清零；不写日志。
- SSH 键盘交互、sudo 密码提示等参考 uniterm 的 `pwPrompt`：**人工确认**，不自动从配置发送。

## 8. UI 架构（AwAUI）

### 8.1 入口与组合根（已核实样例）

```csharp
// Program.cs（参考 samples/HelloWorld/Program.cs）
bool preferGpu = Array.IndexOf(args, "--software") < 0;
return AwAppBuilder.Create()
    .UsePlatformDetect()
    .UseGpuRenderer(preferGpu)
    .UseDefaultTextEngine()
    .ConfigureHost(host => host.UseFluentTheme())   // 主题由 Quasar 令牌覆盖
    .Run<TeraDeckApplication>(args);

public sealed class TeraDeckApplication : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        // 组合根：ModuleHost.Run(ModuleCatalog.CreateDefault()) 构建 Core 服务，再注册 UI Stores
        AppServices.Initialize();
        if (Lifetime is DesktopApplicationLifetime desktop)
            desktop.MainWindow = new Window(new WindowOptions
            {
                Title = "TeraDeck", Size = new Size(1024, 640),   // 默认紧凑尺寸，可按需调整；最小 800×520
                MinWidth = 800, MinHeight = 520,
            })
            { Content = new App() };                             // App.awaui 根组件
        else if (Lifetime is SingleViewApplicationLifetime singleView)
            singleView.MainView = new App();                     // Headless/单视图宿主（测试）
    }
}
```

**默认主题**：`ShellStore.IsDark` 默认 `false`（浅色）。根节点按 `IsDark` 动态挂 `.td-dark`（CSS 令牌切换），主题按钮同时调用 `FluentTheme.SetVariant(root, Dark/Light)` 使 Fluent 控件跟随。

`TeraDeck.App.csproj` 要点（实测，AwAUI 0.2.18）：

```xml
<PropertyGroup>
  <OutputType>WinExe</OutputType>
  <PublishAot>true</PublishAot>
  <AwAUIMarkupBuiltInNamespaces>none</AwAUIMarkupBuiltInNamespaces>
</PropertyGroup>
<ItemGroup>
  <!-- 平台元包按宿主 OS 选择（buildTransitive 自动注入启动注册，无需 AwAUIUseDesktop 属性） -->
  <PackageReference Include="AwAUI" />
  <PackageReference Include="AwAUI.Markup" />
  <PackageReference Include="AwAUI.Desktop.Windows" Condition="宿主为 win" />
  <PackageReference Include="AwAUI.Desktop.macOS"   Condition="宿主为 osx" />
  <PackageReference Include="AwAUI.Desktop.Linux"   Condition="宿主为 linux" />
  <ProjectReference Include="..\TeraDeck.Core\TeraDeck.Core.csproj" />
  <!-- .awaui 编译器不含 [State]/[Computed]/Props 胶水生成，需以 analyzer 方式引用仓库内源码 AwAUI.Generators -->
  <ProjectReference Include="..\AwAUI.Generators\AwAUI.Generators.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
  <AwAUIGlobalStylesheet Include="Styles\quasar.css" />   <!-- 单文件：浅色 :root 令牌 + .td-dark 覆盖 -->
</ItemGroup>
```

> 说明：
> - 实际只需 `AwAUI`（元包：核心运行时、渲染器、文本栈、控件、Fluent 主题）、`AwAUI.Markup`（`.awaui` 编译器）与当前平台的 `AwAUI.Desktop.<OS>` 包。`AwAUI.Generators`（`ReactiveMembersGenerator` / `ComponentGlueGenerator`）未包含在 `AwAUI.Markup` 包中，因此从 AwAUI 源码（MIT）复制到 `src/AwAUI.Generators/` 以 analyzer 方式引用；它不进发布产物。`AwAUI.Shadcn` / `DataGrid` / `Icons.Lucide` 暂未引入，等 M1+ 需要时再评估。
> - 主题令牌只维护 `src/TeraDeck.App/Styles/quasar.css` 一个文件，不再拆 `theme-light.css` / `theme-dark.css`。
> - **NativeAOT 发布**：`dotnet publish src/TeraDeck.App -c Release -r win-x64`（本机需先在环境中提供 MSVC 与 Windows SDK 的 `LIB`/`PATH`；不要在命令行再传 `-p:PublishAot=true`，全局属性会让 `AwAUI.Generators` 触发 NETSDK1207，csproj 中已为生成器项目关闭 AOT/裁剪属性）。
> - `.awaui` 中的写法约束：内建 HTML 布局标签在 AwAUI 中不可用，统一用 `<div class="...">`；事件参数用单引号包裹（`@onclick='() => SelectView("welcome")'`）；`UseStore<T>()` 是实例方法，不能在字段初始化器调用，首次 `Build` 前惰性解析；`TeraDeck.App.Stores` 命名空间与 `AwAUI.UI.Stores` 冲突时使用 `using AwStores = global::AwAUI.UI.Stores;`。

**Headless 界面测试**（不启动真实窗口）：

- `src/Headless/AwAUI.Headless` 在 NuGet 上有正式包 `AwAUI.Headless`（与其它 AwAUI 包同版本 0.2.18），测试项目直接 `PackageReference` 即可，不再复制源码。
- `tests/TeraDeck.App.HeadlessTests`（xUnit）用 `HeadlessPlatform` + `SoftwareRenderBackend` + `SingleViewApplicationLifetime` 挂载真实 `App`：`DefaultScale = 1`，`WindowOptions.Size = 1024×640`，`HostConfiguring = host => host.UseFluentTheme()`，文本引擎注册系统字体回退链 `segoeui.ttf → seguisym.ttf → msyh.ttc → simsun.ttc`（无头环境不依赖嵌入字体）。
- 生成器输入复用 App：`TeraDeck.App.csproj` 把 `App.awaui`、`_Imports.awaui`、`Styles\quasar.css` 声明为 `AwAUIMarkupAdditionalFiles` 并提供目标 `GetTeraDeckAwAUIMarkupFiles`；测试项目通过 `<MSBuild Projects="..." Targets="GetTeraDeckAwAUIMarkupFiles">` 取回后加入 `AdditionalFiles`，Markup 生成器就在测试程序集内生成同命名空间 `TeraDeck.App.App`（引用 App 项目里的 `ShellStore`/`AppServices` 与 Core）。注意 `.awaui` 必须以 `AdditionalFiles`（而非 `Compile`）输入，且路径决定 `_Imports.awaui` 的目录级联。
- 断言方式：遍历元素树（`ClassName` 为空格分隔类名，根是组件外壳，真正的应用根为 `.td-app`），用 `RawPointerEvent` Move/Down/Up 点击按钮中心；断言默认浅色（根无 `td-dark`）、工具栏两个按钮存在且边界在工具栏内、主题切换与侧边栏/欢迎页按钮驱动 `ShellStore`。设置环境变量 `TERADECK_HEADLESS_SHOTS=<目录>` 时输出 `light.png` / `dark.png` 快照供人工目视检查。
- 运行：`dotnet test tests/TeraDeck.App.HeadlessTests`（PowerShell：`$env:TERADECK_HEADLESS_SHOTS="artifacts/shots"; dotnet test tests/TeraDeck.App.HeadlessTests`）。

### 8.2 根布局：Quasar 风格壳

```text
┌──────────────────────────────────────────────────────────────────────────┐
│ 自定义标题栏（可选）+ 工具栏：新建 ▾ | 打开连接 | 命令面板 ⌘K | 主题切换     │
├────────────┬─────────────────────────────────────────────────────────────┤
│ 侧边栏      │ 标签栏： [SSH: prod-1 ×] [DB: mysql/dev ×] [SQLite: local.db ×] │
│ 连接      │ ┌──────────────────────────┬──────────────────────────┐       │
│ ├─ SSH    │ │ 窗格 A（终端或 SQL 编辑器） │ 窗格 B（分屏）             │       │
│ ├─ 本地    │ │                          │                          │       │
│ └─ 数据库  │ └──────────────────────────┴──────────────────────────┘       │
│ 工作区     │ 状态栏：会话状态 | 光标行列 | 编码 | 耗时 | 日志指示            │
└────────────┴─────────────────────────────────────────────────────────────┘
```

- 使用 CSS Flex/Grid 布局；分屏比例来自 `WorkspaceStore.Layout`（`display:flex` + `flex:<ratio>`）。
- `WorkspaceStore : ReactiveStore`（AwAUI `[State]`/`[Computed]` 源生成，零反射）：

```csharp
public sealed partial class WorkspaceStore : ReactiveStore
{
    [State] public partial IReadOnlyList<TabModel> Tabs { get; set; } = [];
    [State] public partial string? ActiveTabId { get; set; }
    [Computed] public TabModel? ActiveTab => Tabs.FirstOrDefault(t => t.Id == ActiveTabId);
    // 方法：OpenTerminal/OpenDatabase/CloseTab/SplitPane/ClosePane/ActivateTab/SaveLayout/RestoreLayout
}
```

- 标签切换/分屏/关闭都通过 `WorkspaceStore.RunAction(nameof(...), () => ...)` 批处理写入，便于测试与 DevTools 观测（AwAUI `ReactiveStore.RunAction`）。
- 会话状态来自 Core 事件：`SessionManager.SessionStatusChanged` 在 App 装配处订阅 → 更新 `SessionStore.Status.Value`（非 UI 线程写入会自动 marshal 到 AwAUI `IDispatcher`，已核实文档）。**注意** AwAUI 文档说明 `State.Value` 的跨线程写入会自动 marshal 到 UI 调度器；仍建议在 Store 方法里尽量在 UI 线程更新。

### 8.3 Quasar 风格设计令牌

目标：视觉接近 Quasar（Material 风格但扁平、主色 `#1976D2`、圆角 4px、阴影分层、Roboto 字体栈）。实现：**纯 CSS 变量 + 少量组件类**，不引入 Quasar 的 JS/WASM。

```css
/* Styles/quasar.css —— 全局令牌（节选） */
:root {
  /* 品牌色（Quasar primary = #1976D2） */
  --td-primary: #1976D2;  --td-primary-hover: #1565C0;  --td-primary-text: #fff;
  --td-secondary: #26A69A; --td-accent: #9C27B0;
  --td-positive: #21BA45; --td-negative: #C10015; --td-info: #31CCEC; --td-warning: #F2C037;
  /* 表面与文字（亮色） */
  --td-page-bg: #F5F5F5; --td-surface: #FFFFFF; --td-surface-2: #FAFAFA;
  --td-text: rgba(0,0,0,.87); --td-text-secondary: rgba(0,0,0,.6); --td-text-disabled: rgba(0,0,0,.38);
  --td-border: rgba(0,0,0,.12); --td-divider: rgba(0,0,0,.12);
  /* 形状与阴影 */
  --td-radius: 4px; --td-radius-sm: 2px;
  --td-shadow-1: 0 1px 5px rgba(0,0,0,.2), 0 2px 2px rgba(0,0,0,.14), 0 3px 1px -2px rgba(0,0,0,.12);
  --td-shadow-2: 0 3px 5px -1px rgba(0,0,0,.2), 0 5px 8px rgba(0,0,0,.14), 0 1px 14px rgba(0,0,0,.12);
  /* 字体（终端区域单独用等宽字体栈） */
  --td-font: Roboto, "Segoe UI", system-ui, sans-serif;
  --td-font-mono: "Cascadia Mono", "JetBrains Mono", Consolas, "Courier New", monospace;
  --td-font-size: 14px;
}
@media (prefers-color-scheme: dark) { :root { /* 或通过 class/主题状态切换 */ } }
```

```css
/* Styles/theme-dark.css */
:root.dark {
  --td-page-bg: #121212; --td-surface: #1E1E1E; --td-surface-2: #2A2A2A;
  --td-text: rgba(255,255,255,.87); --td-text-secondary: rgba(255,255,255,.6);
  --td-text-disabled: rgba(255,255,255,.38); --td-border: rgba(255,255,255,.12);
}
```

- **组件级类名**（以 `q-` 前缀对齐 Quasar 命名，避免与 AwAUI 内部 `aw-*` 冲突）：`q-btn`、`q-btn--primary`、`q-card`、`q-tabs`/`q-tab`/`q-tab--active`、`q-drawer`、`q-item`、`q-field`/`q-input`、`q-table`、`q-banner`、`q-splitter`、`q-toolbar`、`q-badge`、`q-dialog`、`q-menu`。每个在 `.awaui` 组件用 `<style scoped>` 定义或集中在 `Styles/quasar.css`。
- **主题切换**：`SettingsStore.IsDark` → 切换根节点 class `dark`（AwAUI 支持 `FluentTheme.SetVariant(root, ...)` 但 TeraDeck 样式由自定义令牌控制，所以以根 class 为主；两套主题互不依赖 Fluent 令牌，避免 AwAUI 控件默认色泄漏——对 AwAUI 控件（如 `Button`/`DataGrid`）用 `ScopedStyle`/CSS 覆盖 `aw-*` 内部类，**需验证**内部类名是否稳定；若不稳定则自建控件替代）。

**风险与对策**：AwAUI 的 `AwAUI.Controls` 自带 `aw-*` 视觉，覆盖到 Quasar 风格可能受内部结构限制。对策：需要严格 Quasar 外观的控件（按钮、标签页、输入框、对话框、列表项、网格）**用自建 `.awaui` 组件实现**（它们只是 CSS + 少量 JS 一样的逻辑），AwAUI 原生控件只用于不敏感的地方（如滚动容器、`DrawingSurface`）。这反而更符合「不用 Tailwind/Shadcn」的原意。

### 8.4 主要界面

| 界面 | 组件（`.awaui`） | 职责 |
| --- | --- | --- |
| 主壳 | `App.awaui` | 标题栏、工具栏、侧边栏 + 主区 + 状态栏；`ProvideStore` 注入 WorkspaceStore/SessionStore/ConnectionStore |
| 侧边栏 | `ConnectionTree.awaui` | 分组连接列表（SSH/本地/数据库），搜索过滤，右键菜单（连接/编辑/复制/删除/打开新标签） |
| 标签栏 | `TabBar.awaui` | 标签（图标 + 标题 + 状态点 + 关闭），拖拽排序 |
| 终端视 | `TerminalTabView.awaui` + `TerminalCanvas.cs`（`DrawingSurface`） | 终端绘制、键盘输入捕获、选择复制、滚动条、光标闪烁；I/O 经 `TerminalSession` |
| 数据库视 | `DbTabView.awaui` | 上：SQL 编辑器（`CodeEditor` 自建或 AwAUI 文本编辑+语法高亮）；下：`DbResultGrid.awaui`；左侧可折叠 `ObjectTree.awaui` |
| 结果网格 | `DbResultGrid.awaui` | 列头、行虚拟化、NULL 显示、错误/消息面板、受影响行数/耗时；分页/加载更多 |
| 连接编辑器 | `ConnectionEditor.awaui` | 按 `ConnectionTypeDescriptor.FormKind`/Kind 渲染字段（SSH 主机/端口/用户/认证；本地 Shell 选择；DB 主机/库/文件/SSL…），「测试连接」按钮 |
| 对话框 | `Prompts.awaui` + `IPromptService` | 主机密钥确认、密码/口令/OTP 输入、确认删除、错误详情 |
| 命令面板 | `CommandPalette.awaui` | 动作注册表（`ICommandRegistry`）：新建终端/数据库、切换标签、分屏、主题、查找… 键盘优先（参考 motty `command_palette.go`） |
| 设置 | `SettingsDialog.awaui` | 终端字体/回滚/主题/日志级别/默认查询限制 |
| 状态栏 | `StatusBar.awaui` | 当前会话状态、编码、光标行列、查询耗时、日志文件路径 |

### 8.5 自建 Quasar 风格控件库（`TeraDeck.App/Controls`）

由于不使用 Tailwind/Shadcn 组件，且 AwAUI 标准控件的内部类名可能变化，建立轻量自有控件（纯 `.awaui` 组件 + CSS）：`QButton`、`QIconButton`、`QInput`（单行/密码可切换）、`QTextArea`、`QSelect`、`QCheckbox`、`QCard`、`QList/QItem`、`QTabs/QTab`、`QDialog`、`QMenu`、`QTooltip`、`QBadge`、`QSplitter`、`QTree`、`QBanner`。每个控件只暴露少量 Props + 事件（`.awaui` 的 `[Parameter]` 风格需按 AwAUI 实际语法确认，参 `docs/awaui-syntax.md`）。

### 8.6 线程约定与状态更新

| 场景 | 做法 |
| --- | --- |
| Core 事件（会话状态/输出/查询完成） | 事件处理器只做「写入 Store 的 `State<T>`」或 `Dispatcher.Post`；不在事件里直接操作 UI 树 |
| 终端输出 | `TerminalOutputPump` 在 UI 帧里 `Drain` → `TerminalEmulator.Feed` → `InvalidatePaint`（不触发 VDOM 重建） |
| 数据库查询 | `DbService` 返回 `Task<QueryResult>` → await 后在 UI 线程写 `DatabaseSessionStore.Result.Value` |
| 长时间任务 | `CancellationTokenSource` 绑定 UI「取消」按钮；结果通过 `State` 更新 |
| 非 UI 线程写 `State` | AwAUI 文档说明会自动 marshal 到 `IDispatcher`；仍避免在高频循环里写 `State`（用 `SetStyleOverride`/`InvalidatePaint` 做高频视觉） |

### 8.7 命令面板与快捷键

- 快捷键：`Ctrl+T` 新建终端、`Ctrl+Shift+T` 新建数据库标签、`Ctrl+W` 关闭标签、`Ctrl+K` 命令面板、`Ctrl+B` 切换侧边栏、`Ctrl+Shift+D` 分屏（左右/上下）、`Ctrl+Tab` 切换标签、`Ctrl+F` 终端内查找（后续）。
- 所有快捷键映射到一个 `ICommandRegistry`（命令 id + 显示名 + 处理），命令面板与菜单共用。

## 9. 日志（从简）

```csharp
public interface ILog
{
    void Debug(string msg); void Info(string msg); void Warn(string msg); void Error(string msg, Exception? ex = null);
}
```

- 默认实现 `FileLog`：写 `%LOCALAPPDATA%\TeraDeck\logs\teradeck.log`（单文件，超过 5MB 轮转成 `.1`，只保留 2 个文件）；线程安全队列 + 后台写；启动时读 `config.db` `setting:logLevel`（默认 `Info`）；`--verbose` 切 `Debug`。
- 用途限定：连接/断开、错误、关键状态变化（不记录每个字节、不记录密码/SQL 参数值）。SQL 文本只在 Debug 级别记录且截断 500 字符；凭据字段脱敏 `****`。
- 不引入 Serilog/NLog（避免依赖树与 AOT 反射配置）。

## 10. 模块化注册与扩展指南

### 10.1 模块契约（`ITeraDeckModule`）

每个插件/功能单元（内置或新增）都是一个模块类，实现 `TeraDeck.Core` 中的 `ITeraDeckModule`：

```csharp
public interface ITeraDeckModule
{
    string Id { get; }                              // 稳定模块 id，如 "database.sqlite"、"terminal.local"
    IReadOnlyList<string> DependsOn { get; }        // 依赖的其他模块 Id（用于排序；无依赖返回空）
    void Configure(IServiceRegistry services);      // 注册服务、驱动、终端后端、会话工厂、设置键
}

public interface IServiceRegistry
{
    void AddSingleton<T>(T instance) where T : class;
    void AddSingleton<T>(Func<IServiceProvider, T> factory) where T : class;
    void AddDatabaseDriver(IDatabaseDriver driver);
    void AddTerminalBackend(ITerminalBackendFactory factory);
    void AddSessionFactory(ISessionFactory factory);
}

public interface IServiceProvider
{
    T GetRequiredService<T>() where T : class;      // 未注册直接抛错（fail-fast，启动即暴露）
    bool TryGetService<T>(out T service) where T : class;
}
```

- **零反射**：服务注册全部是强类型调用与泛型工厂，AOT/裁剪安全；不允许 `Assembly.GetTypes()` 扫描发现插件。
- **模块列表**：`ModuleCatalog.CreateDefault()` 静态列出内置模块（M0 先空，M1 起逐步加入 `terminal.local`、`terminal.wsl`、`terminal.ssh`、`database.sqlite`、`database.mysql`、`storage.config`）；新增插件 = 在列表里加一行。是否支持将来「外部插件程序集」的动态发现留到 M6 评估（AOT 下需要显式 catalog，不做运行时反射加载）。
- **引导流程**（`ModuleHost`，在 `TeraDeckApplication.OnFrameworkInitializationCompleted` 或 Headless 测试中调用）：
  1. 校验 `Id` 唯一；按 `DependsOn` 做拓扑排序（检测循环依赖与缺失依赖，启动失败并写日志）。
  2. 创建 `ServiceRegistry`，依次调用每个模块的 `Configure(services)`；随后创建 `Core 服务容器`（`Services`）并注册模块自身注册的服务。
  3. 注册 UI 侧 Store/命令（由 App 层的 `AppModule : ITeraDeckModule` 完成），再构建 `SessionManager`、`ConfigStore` 等门面服务。
- **服务生命周期**：全部单例；没有 Scope。需要「每次连接一个」的对象（连接句柄、会话）由各自的工厂（`IDatabaseDriver`/`ISessionFactory`）创建，不进入容器。`IServiceProvider` 只做启动期装配与运行期解析（`GetRequiredService` 可缓存到调用方字段），不做反射激活与属性注入。
- **规则**：模块之间通过接口互相解析（如 `database.mysql` 模块在 `Configure` 里解析 `ISecretStore` 时用工厂延迟解析，避免构造顺序问题）；模块 `Configure` 里只做注册，不做 I/O。
- **测试**：`TeraDeck.Core.Tests` 用 fake 模块验证拓扑排序、依赖缺失/循环报错、重复 Id 报错、驱动/后端注册后 `DriverRegistry`/`SessionFactoryRegistry` 可解析。

### 10.2 新增一种数据库

1. 新建程序集 `TeraDeck.Core.Database.Xxx`（引用驱动 NuGet，引用 `TeraDeck.Core`）。
2. 实现 `XxxDialect : ISqlDialect`（标识符引用、占位符、分页、`Capabilities`、元数据 SQL）。
3. 实现 `XxxConnectionHandle : IDbConnectionHandle`（`IQueryExecutor`/`IMetadataProvider`/… 按能力实现）。
4. `XxxDriver : IDatabaseDriver`（`Descriptor`、`Dialect`、`ConnectAsync`）。
5. 新增模块 `XxxDatabaseModule : ITeraDeckModule`：`Id = "database.xxx"`，在 `Configure` 里调用 `services.AddDatabaseDriver(new XxxDriver())`。
6. 组合根 `ModuleCatalog.CreateDefault()` 加一行 `new XxxDatabaseModule()`；若需要专属表单字段，在 `ConnectionTypeDescriptor.FormKind` 指向的编辑器里加分支，或扩展 `DbOptions.Params`。
7. 测试：`TeraDeck.Core.Tests` 用 mock 连接句柄测方言拼接与模块注册；集成测（可选）指向真实实例。

### 10.3 新增一种终端/远程连接

1. 实现 `ITerminalBackend`（`StartAsync/WriteAsync/ResizeAsync/Output/Exited`）+ `ISessionFactory`（包装成 `ITerminalSession`）。
2. 新增模块 `XxxModule : ITeraDeckModule`，在 `Configure` 里 `services.AddTerminalBackend(...)` / `services.AddSessionFactory(...)`。
3. 在 `ModuleCatalog.CreateDefault()` 加一行。UI 的 `TerminalTabView` 不需要改动。
4. 远程桌面类（下一阶段）：先落 `IRemoteDesktopBackend` 契约（参 motty `desktop.Session`：`Present(脏矩形)`、`SendPointer/Wheel/Key/Text/Clipboard/SetActive/Close`）+ `RemoteDesktopTabView`（`DrawingSurface` 绘制帧缓冲 + 输入转发）；协议实现（VNC/RDP）经 `ITransport` 取流，同样以模块注册。

### 10.4 新增一种连接配置表单

- `ConnectionTypeDescriptor.FormKind`（如 `ssh`、`local-shell`、`db-network`、`db-file`）决定 `ConnectionEditor` 的字段布局；新字段优先放到 `Options.Params`（键值扩展包）或对应 `*Options` 记录的新可选属性（需要表单时更新 `ConnectionEditor` 的 Kind 分支）。

## 11. 安全考量

- **凭据**：字段级加密（AES-256-GCM）+ 系统密钥保护；`ConnectionProfile` 不含秘密；日志脱敏；进程内 `char[]` 用完清零。
- **主机密钥**：首次连接确认、变化告警；`known_host` 记录可读写（存于 `config.db`，后续支持 OpenSSH 格式导入导出）。
- **SQL**：标识符经方言转义；值只用参数；「写操作需确认」开关（对非 SELECT 语句弹出确认，参考 dbx 写解锁思想，一期为可配置提示）。
- **终端**：不自动发送 sudo/su 密码；bracketed paste 可防意外执行；粘贴多行时提示。
- **本地文件**：配置目录权限（`config.db` 仅当前用户可读：Windows 用户 Profile ACL + DPAPI 保护主密钥；Unix 目录 0700、文件 0600）。
- **依赖**：尽量选择无反射/无动态生成、支持 AOT 的库；发布时检查 AOT 警告为 0。

## 12. 测试与验证

- **单元测试**（`TeraDeck.Core.Tests`）：方言 SQL 生成（`BuildPagedTableQuery` 等）、`ScriptSplitter`、`ConfigStore`（SQLite）往返/hash-skip/软删除/迁移/损坏隔离、`SecretStore` 加解密往返、`WorkspaceLayout` 树的 split/close/序列化往返、`SessionFactoryRegistry` 解析。
- **终端测试**（`TeraDeck.Terminal.Tests`）：喂入 ANSI 序列（颜色、清屏、光标移动、备用屏、宽字符、OSC7/133）后断言屏幕快照（黄金文本）；与 xterm/真实 `cat` 输出对比。
- **集成测试**（可选/CI 跳过）：SQLite 内存/临时文件执行查询；本地 PowerShell 启动 `echo hi` 读输出；SSH 用本地 OpenSSH server（可选）。
- **UI 验收**：AwAUI Headless（`AwAUI.Headless` + `SoftwareRenderBackend`）可在测试里渲染组件为 PNG 快照或断言元素树/样式；DevTools F12 手动调试；`awaui dev --agent`/`awaui debug` 可用于自动化 UI 验收（参考 AwAUI 官方说明）。
- **AOT 验证**：`dotnet publish src/TeraDeck.App -c Release -r win-x64 -p:PublishAot=true`；确认无 `IL2xxx` 反射警告、单文件启动运行、终端与 SQLite 基本流程可用。注意 `SSH.NET`/`MySqlConnector` 的反序列化/工厂注册等 AOT 警告，必要时用 `DynamicDependency`/`RdXml` 或换库。

## 13. 里程碑

| 阶段 | 内容 | 产出/验收 |
| --- | --- | --- |
| M0 骨架 | 解决方案 + `Directory.Build.props` + AwAUI HelloWorld 壳（Quasar 壳初版）+ `TeraDeck.Core` 空接口 + 模块机制（`ITeraDeckModule`/`IServiceRegistry`/`ModuleHost`/`ModuleCatalog`） | 窗口可启动；AOT 单文件 publish 成功；Core 引用检查测试与模块注册测试通过 |
| M1 本地终端 | `LocalShellBackend`（ConPTY）+ `TerminalEmulator` + `TerminalCanvas` + `TerminalOutputPump` | 标签页打开 PowerShell/cmd，输入输出、resize、回滚正常 |
| M2 SSH 终端 | `SshBackend`（SSH.NET）+ 主机密钥确认 + 密码/私钥/键盘交互 + 连接编辑器 SSH 表单 | 连到真实 SSH，认证/断开/重连；隧道本地转发可用 |
| M3 SQLite | `SqliteDriver` + `SqliteDialect` + SQL 编辑器 + 结果网格 + 对象树（表列表） | 打开 `.db` 文件，执行查询，浏览表数据 |
| M4 MySQL | `MySqlDriver` + `MySqlDialect`（元数据、分页、脚本拆分） | 连接 MySQL，查询/浏览/错误消息 |
| M5 工作区完善 | 分屏布局 + 布局持久化 + 命令面板 + 设置 + 主题切换 + 侧边栏分组 | 重启恢复工作区；暗色主题 |
| M6 扩展验证 | PostgreSQL 驱动接入（验证「新增数据库不改 UI」）；WSL 终端；Telnet | 新增驱动只加程序集+注册 |

## 14. 待验证清单（实现前需做最小样例）

1. **AwAUI 包与模板**：NuGet 上 `AwAUI` 元包 + `AwAUI.Markup` + `AwAUI.Desktop(.Windows)` 的准确包名/版本；`awaui-app` 模板生成项目能否在 .NET 11 下 AOT 发布。
2. **AwAUI 输入/焦点 API**：`.awaui` 键盘事件（`@onkeydown`/`@onkeypress`）、焦点管理、剪贴板 API（终端复制粘贴）；`IDispatcher` 的访问方式。
3. **AwAUI 自绘 API**：`DrawingSurface`/`PaintSurface` 的 C# 组件写法（非 `.awaui` 模板），`InvalidatePaint`、`DisplayList` 缓存、`TextLayout`/`GlyphRun` 等宽字体测量、`FluentTheme.SetVariant` 与自定义根 class 主题切换能否共存。
4. **AwAUI 控件内部类名稳定性**：`aw-*`/`part` 是否可被 CSS 覆盖；若不稳定，确认自建控件方案可行（`.awaui` 组件参数/事件/插槽语法参 `docs/awaui-syntax.md`）。
5. **SSH 库**：`SSH.NET` 在 `PublishAot=true` 下的警告与运行情况；是否支持 keyboard-interactive、`direct-tcpip` 转发、代理、keepalive；若不满足，评估替代（`Renci.SshNet` 即 SSH.NET；`Tmds.Ssh`（基于 .NET 的现代 SSH 客户端，AOT 友好）——查 NuGet 可用性与 API）。
6. **数据库驱动 AOT**：`Microsoft.Data.Sqlite` + `SQLitePCLRaw.bundle_e_sqlite3` 单文件发布（native lib 随包）；`MySqlConnector` AOT 警告；如有问题，确认最小化的 `DynamicDependency` 配置。
7. **ConPTY P/Invoke**：`CreatePseudoConsole` 在 .NET 11 AOT 下的可用性（部分 Windows 版本需要 `conpty.dll`/`OpenConsole.exe`，需确认 Windows 10 1809+ 内置行为）；或使用 `Microsoft.Windows.Console.ConPTY` 包。
8. **AwAUI 性能**：终端 `DrawingSurface` 高频重绘（`InvalidatePaint`）与 `DataGrid` 1 万行虚拟滚动的帧耗时；`Texture`/字形缓存预算（`UseRenderCacheOptions`）。
9. **SQLite 配置库 AOT**：`Microsoft.Data.Sqlite` + `SQLitePCLRaw.bundle_e_sqlite3` 在 `PublishAot=true` 单文件发布下可打开/读写 `config.db`（`SQLITE_CORRUPT`/迁移/软删除），单文件发布时 native `e_sqlite3` 随包。
10. **Quasar 令牌覆盖**：在 AwAUI 中用 `AwAUIGlobalStylesheet` 定义 `--td-*` 变量与 `.q-*` 类，验证 `@media (prefers-color-scheme)` 与根 class 切换；与 AwAUI `aw-*` 主题布局共存。


