# Motty 架构研究（ref/motty-main）

> 研究对象：`ref/motty-main`（Go 1.26 桌面 SSH/终端客户端，自带 Viva GUI 框架，纯 Go 无 cgo，单文件发布）。
> 目的：为 TeraDeck（.NET 11 + AwAUI，AOT，终端 + 数据库 + 远程桌面）提炼可借鉴、可复用的设计方式。
> 文中路径均相对 `ref/motty-main/`。标注「推断」的内容是根据命名与依赖关系得出，未逐行验证。

## 1. 产品与代码全貌

| 维度 | 事实 | 证据 |
| --- | --- | --- |
| 语言 / 运行时 | Go 1.26（`go.mod`），`replace github.com/vivaui/viva => ../viva`（自研 GUI 框架 Viva） | `go.mod` |
| 第三方 | `golang.org/x/crypto`（SSH/SFTP，带 `third_party` fork）、`creack/pty`、`pkg/sftp`、`modernc.org/sqlite`（纯 Go）、`go-winio`、`purego` | `go.mod` |
| 入口 | `cmd/motty/`：`main.go`、`main_web.go`、`headless.go`、`mcp_serve.go`、`mcp_bridge.go`、`apply_update.go` 等 | `cmd/motty/` |
| 内部包 | `internal/` 下约 80 个包：`workbench`（主 UI + 状态机，644 个非测试文件）、`term`、`workspace`、`desktop`、`sshconn`、`localshell`、`rfb`、`rdpcore`、`spice`、`vault`、`configstore` 等 | `internal/` |
| 文档 | `docs/`：`remote-desktop.md`（833 行）、`custom-themes.md`、`highlight-rules.md`、`security-keys.md`、`specs/` 等；站点在 `website/` | `docs/` |
| 定位 | 终端 + SFTP + 端口转发 + 远程桌面（VNC/RDP/SPICE）+ AI 助手 + 监控；支持 SSH/Telnet/串口/ADB/mosh/ET/本地 Shell/WSL/Git Bash | `README.zh-CN.md` |

**总体架构特征**：`workbench` 是一个「单窗口同步状态机」——`State`（`internal/workbench/workbench.go:501`）持有全部窗口状态，绘制同步读取、从不阻塞；所有网络/IO 在后台 goroutine，结果经事件唤醒窗口线程；终端解析走「Drain 拉取 + Wake 唤醒」模型，没有通道驱动的重渲染。

## 2. 核心领域模型

### 2.1 布局与工作区（`internal/workspace`）

纯同步、无后台工作的布局核心（与 UI 无关，可单测）：

- `Layout`（`layout.go`）：一个工作区的**分屏树**。`Node` 是不可变视图（`ID/Parent/Kind/Session/Axis/Ratio/First/Second`）；内部用 `slots []slot` 扁平数组 + 16 位索引 + 16 位 generation 位组成句柄（`nodeIndexBits = 16`），复用槽位不会让旧 ID 复活。`Kind` 为 `KindLeaf`/`KindSplit`，`Axis` 为 `Horizontal`/`Vertical`，`Ratio` 是分给 `First` 的比例。
- `Deck`（`deck.go`）：**工作区标签 + 分屏树 + 窗格/会话绑定**的所有者。`workspaceRecord` 含 `layout`、`panes []Pane{ID, SessionID}`、`activePane`、`context`（侧边面板状态）、`revision`。提供 `Create/ActivateWorkspace/SetLocked/SetNamed/Close…`，有 `MaxWorkspaces`、`MaxPanes`（`PaneLimit` 归一化到 `MinMaxPanes..MaxPanes`）。
- `spec.go` 的 `LayoutSpec`：可序列化的布局规格（用于保存/恢复/跨窗口移动）。
- **设计要点**：布局核心不持有任何会话对象（只存 `SessionID`）；`workspace` 包不依赖 `workbench`、不依赖 UI。

### 2.2 会话（`Session`）与窗格的分离

`internal/workbench/model.go:324` 的 `Session` 就是「一个终端标签页」：连接信息（`Host`、`Address`、`HostID`）、运行时连接/终端状态（`term *terminal`，远程桌面在 `desk *desktopView`）、标题/颜色/锁定、登录命令结果（`loginResults`）、工作区命令（`workspaceCommand`）等。**传输与终端状态、展示状态三者分离**（注释原文：`conn owns the network, term holds the screen and the shell, the other fields are what the window last read from the connection`）。

`Host`（`model.go` 顶部）是「一个保存的目标」：`Protocol`（`hostProtocol`：`protocolSSH/Telnet/Serial/VNC/RDP/WSL/ADB/Web/SPICE`，`protocol.go:31`）、`Terminal`（`hostTerminal`：`terminalSSH/Mosh/ET` 作为 SSH 内部的载波，而不是新协议）、地址/用户/端口、`Auth`、`Identity`、`Credential`（引用保险库 id）、`Algo`、`SSHOptions`、`Line`（串口设置）、`WSLDirectory` 等。**mosh/ET 被建模为 SSH 的「终端载波」，VNC/RDP/SPICE 是独立协议**——分层清晰。

### 2.3 终端屏幕模型（`internal/term`）

纯 Go 终端模拟器：`cell.go`、`csi.go`、`color.go`、`clipboard.go`、`cwd.go`、`clone.go` 等；支持 256 色/真彩色、备用屏、5000 行回滚、宽字符/组合字符、鼠标上报、同步更新（DECSET 2026）、win32-input-mode、kitty 键盘协议。`termsize.Size`（`internal/termsize`）统一「单元格 grid + 像素文字区」四元组（TIOCGWINSZ 的 rows/cols/xpixel/ypixel），供 SSH pty-req / window-change 与本地 ConPTY 共用。`cwd.go` 解析 OSC 7 上报目录、OSC 133 提示符标记（`SetCwdChange`/`SetPromptReady`）。

**关键回调设计**：`term.Terminal` 在 `Write` 解析期间通过 `SetCwdChange/SetCwdReport/SetPromptReady/SetPromptStart` 回调把带内事件交给 owner，且回调「运行在 owner 线程、不可阻塞」。这是「终端 → 应用层」信息流的干净接口。

## 3. 统一的 Shell 抽象（终端类后端）

`internal/workbench/terminal.go:36` 定义 `Shell` 接口，`workbench` 只依赖它：

```go
type Shell interface {
    Drain(dst []byte) []byte           // 拉取自上次以来的输出（由窗口线程调用）
    WatchOutput(fn func())             // 输出到达时回调（可在 reader goroutine，不可阻塞）
    Write(p []byte) bool               // 输入排队，不阻塞
    Resize(size termsize.Size)         // 行列 + 像素
    Done() <-chan struct{}             // 结束信号
    Err() error                        // 结束原因
    Close()
}
```

满足它的实现遍布多个传输：`sshconn.Shell`（`sshconn/shell.go`）、`localshell.Shell`（`localshell/shell.go`）、`mosh.Client`、`et.Client`、`telnet.Session`、`serial.Session`，以及 `workbench` 内的薄适配器（`adbStartupShell`、`etShell`、`moshShell`）。可选能力用**小接口断言**表达：`predictedInput`（SSH 输入确认 `LastInputID/AckedInputID/LinkAlive`）、`pinger`、`sharer`、`debugTracer`、`Connection` 的 `OpenSFTP/DialContext/DialShellContext/Listen/RunCommand/Exec/StreamCommand`。

**设计要点**：
- 接口「定义在使用方」（`Connection` 接口就定义在 `workbench/connection.go`），便于测试用替身替换网络。
- 可选能力用 Go 的隐式接口 + 类型断言（`sharer`、`pinger`、`predictedInput`…），而不是把几十个方法塞进一个臃肿接口。
- 交互终端（PTY、字节流 + 尺寸）与「一次性命令」（`Exec/RunCommand/StreamCommand`）在同一 Connection 上共存。

### 3.1 本地 Shell：cmd / PowerShell / WSL / Git Bash

`internal/localshell`（每个平台一个 `backend_*.go`：Unix 用 pty，Windows 用 `conpty_windows.go` + `conpty/` 里的 `conpty.dll`）：

- `Config`（`shell.go`）：`Cols/Rows`、`PixelWidth/PixelHeight`、`Shell`（程序路径，空 = 平台默认）、`FallbackShells`（如系统策略阻止 `powershell.exe` 时回退）、`Args`/`UserArgs`、`Dir`、`Env`、`WSLScript`、`WSLUser/WSLDirectory`、`Notify func()`。
- **Shell 发现**（`discovery.go` / `discovery_windows.go`）：每类 shell 给一组候选名/路径，逐个 `LookPath`，每类只取第一个可用，去重后返回 `[]Choice{Name, Path, Default}`。
- **WSL**（`wsl.go`、`wsl_windows.go`）：用**伪路径** `wsl:<发行版名>` 复用「Shell 选择」机制（`WSLShell(distro)`、`WSLDistro(shell)`、`validDistro` 校验名字），不与 Windows 可执行文件名冲突；`InstalledWSL` 执行 `wsl.exe --list --quiet`（带 `WSL_UTF8=1`、`CREATE_NO_WINDOW`），输出可能是 UTF-16 或 UTF-8，`ParseWSLDistros` 兼容解码并过滤服务发行版；默认发行版通过注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Lxss` 的 `DefaultDistribution` 读取而不启动 wsl；启动用 `wsl.exe --cd` 或环境变量传递目录（避免命令行引号问题）；Git Bash 等 bash 自动追加 `--login -i`（`ArgsFor`）。
- 本地 shell 与远程 shell 有**完全相同的 `Shell` 形状**（见包注释），因此终端渲染、输入、搜索、日志对二者无差别。

### 3.2 shell 类型识别（`internal/shellkind`）

`Kind`：`POSIX / PowerShell / Cmd / Fish / Nushell / Console / Unknown`。`FromProgram(program)` 按可执行名分类（`wsl:` 前缀 → POSIX）。`Probe` 是一条所有 shell 都能「理解但展开不同」的命令 `echo "motty-shell:$PSVersionTable$FISH_VERSION"`，`ParseProbe` 按输出区分（cmd 原样打印引号、PowerShell 输出 `System.` 前缀、POSIX 展开为空…）。提供 `SupportsExec` 判断是否能对其投送命令。

**意义**：TeraDeck 的「终端内容辅助 / 目录跟随 / 提示符」等功能都需要知道 shell 家族，这套「探针命令 + 解析」可低成本移植。

## 4. 统一桌面抽象（远程图形类后端，`internal/desktop`）

`docs/remote-desktop.md` 与 `internal/desktop/desktop.go` 给出完整的「协议无关」桌面会话接口：

```go
type Session interface {
    Info() Info                      // 协议、远端名称、是否加密
    Size() (w, h int)
    Present(dst Presenter) bool      // UI 线程：尺寸变化时 Resize，之后只 Update 脏矩形
    Done() <-chan struct{}; Err() error
    SendPointer(x, y int, b Buttons) error
    SendWheel(x, y int, w Wheel, b Buttons) error
    SendKey(KeyEvent) error          // Key（命名键）或 Rune（字符）+ Down
    SendText(string) error           // IME 上屏、粘贴
    SetClipboard(string) error; RemoteClipboard() (string, bool)
    Bells() int
    SetActive(bool)                  // 不可见时不再请求画面数据
    Close() error
}
```

- `Presenter`（`Resize` + `Update(x, y, w, h, pix, stride)`，BGRA、第四字节未定义）由 UI 的 `gfx.Surface` 实现；`desktop.Frame` 是给自带帧缓冲的后端（VNC）复用的共享实现（BGRA + 脏矩形列表）。
- 可选能力同样用小接口：`LockKeySynchronizer`（RDP 同步 Caps/Num/Scroll Lock）、`FileReceiver`（剪贴板文件传输）、`Resizer`（运行中改分辨率）、`PointerSource`、`LatencySource`、`AccountSource` 等。
- **拨号器注入**：`Dialer` 是字节流（直连 TCP / HTTP·SOCKS 代理 / SSH 连接的一个 channel），后端**从不自己拨号**——这是「SSH 跳板到 VNC/RDP」无需每个协议重写的关键。
- 三个后端：VNC（`internal/rfb` 纯 Go RFB + `internal/desktop/vnc` 的 `session.go`/`keysym.go`）、RDP（`internal/rdpcore` 纯 Go 客户端 + `internal/desktop/rdp/session.go` + `scancode.go`/`h264.go`）、SPICE（`internal/spice` + `internal/desktop/spice`）。
- 工作台侧（`workbench/desktop.go`）对「任意 `desktop.Session`」统一做：适配/100% 缩放、全屏、键盘捕获与释放（`Ctrl+Alt+G`）、剪贴板同步、重连、状态栏延迟显示；**新协议接入时 workbench 无需改动**。
- 键位模型：`KeyEvent{Key, Rune, Typed, Down, Repeat}`，修饰键作为独立按键事件发送；后端负责把命名键映射到自己的词表（VNC：X11 keysym；RDP：scancode 或 Unicode 事件）。

**对 TeraDeck 的意义**：未来 VNC / RDP 不应各自写一套视图；应定义与 motty 同构的 `IRemoteDesktopSession` 接口（有 `Present` 式脏矩形推送 + 输入/剪贴板回调），让统一的「远程桌面视图」消费它；并且「传输」与「协议」正交，通过 SSH 隧道复用。

## 5. Workbench：单窗口状态机与事件循环

- `State`（`workbench.go:501`）包含：`hostCatalog`（主机目录/跳板/密钥/代理/超时）、`sessions []Session`、`config *configstore.Store`、`savedState`（`lastSaved/pristine` 用于去重保存）、`workspaceTabs`/`panes`（从 `Deck` 投影）、终端日志面板、文件/SFTP 窗口、AI 面板、各弹层与菜单状态等。
- **线程模型**（代码注释可证）：UI 线程只做「读状态 + 绘制 + 处理输入」；output 由 reader goroutine 写入 `Shell` 的输出缓冲，并通过 `WatchOutput(fn)` 唤醒窗口；窗口在 `Wake` 中 `Drain` 输出喂给 `term.Terminal`（并受 `pumpBudget` 时间预算约束，多窗格共享）；输入经 `Write` 入队由写 goroutine 发出。**没有任何阻塞 UI 线程的网络调用**；会慢的打开 shell 操作通过 `opensShellSlowly()` 标记，由 workbench 放到非 UI 线程。
- **保存/恢复**：`workspace/spec.go` + `savedState` 保存工作区/窗格布局与偏好；`saveBlocked/saveRetrying` 处理「文件来自更新版本」与写入冲突重试（先刷新再重试）。布局/窗口位置按 `windowID` 归档，多窗口互不覆盖。
- **命令面板**：`command_palette.go` 等把标签、分屏、SFTP、转发、助手等动作注册为命令，键盘优先。
- **侧边栏导航页**（`sidebar_pages.go:114`）：`Hosts / Workspaces / Monitor / SessionLogs / Keychain / Proxies / Forwards / KnownHosts / Snippets / Notes`，以表 `sidebarPages` 声明顺序、图标与分组，用户可隐藏/排序。

## 6. 配置、凭据与已知主机

- **`internal/configstore`**：整个应用配置存在**一个 SQLite 文件**中，记录模型为 `(kind, id, stamp, deleted, payload)`，`stamp` 用于多设备合并（后写胜出、删除留墓碑、合并与顺序无关），另有不合并的本机 `local` 表；纯 Go `modernc.org/sqlite`，权限 `0600` 在 `0700` 目录内，使用回滚日志（不产生 WAL 副文件），有 `schemaVersion`/迁移、`ErrTooNew`、`MaxPayload = 1 MiB`。目录注释称「store 不关心 payload 语义」。
- **`internal/vault`**：所有已保存密钥（SSH 密码、key passphrase、API key 等）在一个文件里；每条记录用 AES-256-GCM 以随机 32 字节数据密钥密封，数据密钥放系统密钥存储（Keychain / Windows Credential Manager / Secret Service），无系统存储或便携场景用旁边的 key 文件（`FileKeystore`，文档明确说明代价）；记录 id 是名字的 keyed hash，记录名本身加密；`Keystore` 接口（`Store/Load/Delete`）与 `Sealer` 接口（系统数据保护）可替换；旧版主密码（Argon2id）仅保留一次性升级转换（`ConvertLegacy`）。
- **`internal/knownhosts`**：`parse.go/write.go/knownhosts.go` 实现 OpenSSH 风格 known_hosts。
- `Host.Credential` 只存保险库条目 id，密码本身不进入设置文件（`remote-desktop.md` 也强调密码永远不写入设置文件）。

## 7. SSH 层（`internal/sshconn`）

`Conn`（`conn.go:415`）是异步状态机：`Dial(config) *Conn` 立即返回；`Status()` 暴露进度（连接中/需信任主机密钥/需密码/需私钥口令/需动态验证码/已连接/失败…）；`TrustHostKey(save)/RejectHostKey`、`SubmitPassword`、`SubmitAnswers`、`SubmitKeyPassphrase`、`SkipIdentity`、`Cancel` 驱动状态机前进；`OpenShell(ShellConfig)`、`OpenSFTP()`、`DialContext`、`Listen`、`RunCommand/Exec/StreamCommand`、`Ping`（测 RTT）、`Share(notify)`（同一认证客户端借给另一个标签页用，省一次登录）。还包含：`algorithms.go`（算法协商可配置）、`certificate.go`、`agentdial*.go`/`agentfwd.go`（ssh-agent）、`proxy.go`/`proxycommand*.go`、`hostkey.go`、`keepalive`、`kerberos_*.go`、`x11.go`、`sudo*.go`、FIDO/security-key askpass（`cmd/motty/fido_askpass.go`）等。SFTP 在 `internal/sftpclient`（`Remote` 接口），`workbench` 内可旁路直连（`sftp_direct.go`）与辅助传输（`OpenSFTP` 用独立 `FileClient`，避免大流量与交互 shell 抢 TCP send buffer）。

## 8. 其他值得注意的工程实践

- **功能边界显式化**：`docs/remote-desktop.md` 用表格列出每部分归属（位图在 Viva、RFB 在 `rfb`、`Session` 契约在 `desktop`、标签/缩放/重连在 `workbench`），并有一节「对边界说实话」列出各协议目前做不到的事。
- **持久化约定**：会话日志也存 SQLite（`internal/sessionlog`：`store.go/query.go/queue.go`）；配置用 `configstore`；`diag` 维护环形近期日志供诊断报告。
- **测试**：大量 `_test.go` 与无头验收（如桌面 `Present` 的焦点/键盘/空闲调度测试）。
- **纯 Go 约束**：`modernc.org/sqlite`、纯 Go 的 VNC/RDP 客户端（`rfb`/`rdpcore`），`conpty` 通过 Windows API 调用，无 cgo；这与 TeraDeck 的「AOT 可用」目标类似——尽量选无运行时反射/无 IL 动态生成的依赖。

## 9. 可借鉴的 10 条模式（面向 TeraDeck）

1. **布局核心与 UI 分离**：`Layout/Deck` 纯数据结构、只引用 `SessionID`；保存/恢复布局只需序列化 `LayoutSpec`。→ TeraDeck 的 `WorkspaceLayout` 用同一思路（扁平槽位 + 节点句柄 + 比例），不直接引用 ViewModel。
2. **一个 `Shell` 接口统一所有终端后端**（SSH、本地 cmd/PowerShell、WSL、未来 Telnet/串口），配合「Drain + WatchOutput + Write + Resize」事件模型 → .NET 用 `ITerminalBackend`（`event Action<ReadOnlyMemory<byte>> Output` 或 `OutputAvailable` 异步信号 + 读缓冲；`WriteAsync`/`Resize`/`Close`/`ExitReason`）。
3. **可选能力用小接口**（`sharer`、`pinger`、`predictedInput`、`Resizer`…）而不是巨型接口 → .NET 允许多个可选接口 + `is`/`as` 检测（无反射，AOT 友好）。
4. **远程桌面统一 `Session` 契约**：`Present(Presenter)` 只推脏矩形 + `SendPointer/Key/Text/Clipboard`，未来 VNC/RDP 只写后端不改视图。
5. **传输与协议正交**：`Dialer` 注入（直连 / 代理 / SSH channel），任何协议都能穿 SSH 隧道。
6. **本地 Shell 的发现与 WSL 建模**：候选程序表 + `LookPath` + 去重；WSL 用 `wsl:<distro>` 伪 Shell 名与 `wsl.exe --list --quiet`；`shellkind` 探针识别 shell 家族。
7. **`configstore` 记录模型**：SQLite 单文件 + `(kind, id, stamp, deleted, payload)` + 断网/多设备合并语义；对 TeraDeck 来说至少「单文件 + schema 版本 + 迁移 + 设备本地表」值得借。
8. **`vault` 凭据模型**：数据密钥在 OS 密钥库（Windows Credential Manager 可直接调 Win32 API，AOT 无问题），记录名与内容都加密；`Host` 只引用凭据 id。
9. **SSH 连接共享**：`Share(notify)` 把同一个已认证连接借给别的标签页/子系统（SFTP、跳板、远程桌面），避免重复登录；与 dbx 的 `transport_layers` 互为补充。
10. **文档化边界与线程契约**：每层写明归属、线程归属、做不到什么；接口契约写成「可被替身实现」的窄接口。

**不建议照搬**：`workbench` 644 个文件的巨型单包（TeraDeck 应按功能拆模块）；自研 GUI 框架与自绘控件；Go 隐式接口在 C# 中需要显式接口 + 扩展方法模拟；`configstore` 的多设备合并（一期可只保留单机语义）。

## 10. 与 TeraDeck 的映射（初步，详见 `docs/design.md`）

| Motty 概念 | TeraDeck 对应（.NET 11 / AwAUI） |
| --- | --- |
| `workspace.Layout` / `Deck` | `WorkspaceLayout`（分屏树）+ `WorkspaceDeck`（标签/窗格/会话绑定）+ `LayoutSpec` |
| `Session`（终端标签）/ `Host`（保存目标） | `TabSession` / `ConnectionProfile`（数据库与终端/远程桌面统一为 profile 的 `Kind`） |
| `Shell` 接口 | `ITerminalBackend`（SSH、cmd、PowerShell、WSL 等实现） |
| `sshconn.Conn` 状态机 | `SshConnection`（`Status` 状态流、主机密钥确认、密码/口令/OTP 提交、`OpenShell/OpenSftp/DialTunnel`） |
| `localshell`（ConPTY） | `LocalShellBackend`（Windows ConPTY / Unix pty）+ `ShellDiscovery` + `WslDetection` |
| `desktop.Session` | `IRemoteDesktopSession`（未来）+ `RemoteDesktopView` |
| `vault` / `configstore` | `SecretVault`（DPAPI / Credential Manager）+ `ConfigStore`（SQLite） |
