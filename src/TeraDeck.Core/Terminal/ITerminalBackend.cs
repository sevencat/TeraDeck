namespace TeraDeck.Core.Terminal;

/// <summary>终端后端元信息。</summary>
public sealed record TerminalBackendInfo(string Kind, string? RemoteOs = null, string? RemoteDistro = null, string Encoding = "utf-8");

/// <summary>终端尺寸（列 × 行）。</summary>
public readonly record struct TerminalSize(int Columns, int Rows);

/// <summary>后端退出事件。</summary>
public sealed record TerminalExit(int? ExitCode, string? Reason = null);

/// <summary>启动参数：本地 Shell / WSL 名称 / SSH 目标等（具体字段 M1 起补齐）。</summary>
public sealed record TerminalStartOptions(string Shell = "", IReadOnlyList<string>? Arguments = null, TerminalSize? Size = null);

/// <summary>终端后端窄接口：本地 Shell / WSL / SSH / Telnet 同构实现（见 §5.1）。</summary>
public interface ITerminalBackend : IAsyncDisposable
{
    TerminalBackendInfo Info { get; }

    /// <summary>后端原始输出字节（来自 PTY / 网络）。</summary>
    event Action<ReadOnlyMemory<byte>>? Output;

    event Action<TerminalExit>? Exited;

    Task StartAsync(TerminalStartOptions options, CancellationToken cancellationToken);

    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    Task ResizeAsync(TerminalSize size, CancellationToken cancellationToken);

    Task DisconnectAsync();
}

/// <summary>终端后端工厂：每个 <c>ITerminalBackend</c> 实现对应一个工厂，由模块注册。</summary>
public interface ITerminalBackendFactory
{
    /// <summary>对应的连接 Kind（如 <c>"local.shell"</c>、<c>"wsl"</c>、<c>"ssh"</c>）。</summary>
    string Kind { get; }

    ITerminalBackend Create();
}
