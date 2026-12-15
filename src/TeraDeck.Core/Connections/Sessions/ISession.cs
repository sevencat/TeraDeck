using TeraDeck.Core.Models;

namespace TeraDeck.Core.Connections.Sessions;

/// <summary>会话类型（与 ConnectionProfile.Kind 对应前缀区分：终端/数据库/远程桌面）。</summary>
public enum SessionKind
{
    Terminal,
    Database,
    RemoteDesktop,
}

/// <summary>会话状态。</summary>
public enum SessionState
{
    Connecting,
    Connected,
    Disconnected,
    Failed,
    Closed,
}

/// <summary>统一的会话生命周期接口（终端与数据库共用；按能力见 ITerminalSession/IDatabaseSession）。</summary>
public interface ISession : IAsyncDisposable
{
    string Id { get; }

    SessionKind Kind { get; }

    SessionState State { get; }

    ConnectionProfile Profile { get; }

    event Action<SessionState>? StateChanged;

    Task ConnectAsync(CancellationToken cancellationToken);

    Task DisconnectAsync();
}

/// <summary>终端会话能力面（M1 起补充终端模型与输入输出）。</summary>
public interface ITerminalSession : ISession;

/// <summary>数据库会话能力面（M3 起补充查询与元数据）。</summary>
public interface IDatabaseSession : ISession;

/// <summary>会话工厂：按连接 Kind 创建会话，由模块注册。</summary>
public interface ISessionFactory
{
    /// <summary>支持的连接 Kind（如 <c>"ssh"</c>、<c>"local.shell"</c>、<c>"db.sqlite"</c>）。</summary>
    string Kind { get; }

    ISession Create(Guid sessionId, ConnectionProfile profile);
}
