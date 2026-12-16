using Renci.SshNet;
using DbDeck.Core.Models;

namespace DbDeck.Core.Transports;

/// <summary>
/// SSH 本地端口转发隧道（对应 dbx 的 transport_layers / ssh_tunnel）：
/// 使用 SSH.NET 的 <see cref="ForwardedPortLocal"/> 在 127.0.0.1 监听一个端口，
/// 把每个 TCP 连接经 SSH 的 direct-tcpip 通道转发到 remoteHost:remotePort（等价 OpenSSH 的 -L）。
/// </summary>
public sealed class SshTunnel : IAsyncDisposable
{
    private readonly SshClient _client;
    private readonly ForwardedPortLocal _port;
    private bool _disposed;

    /// <summary>本地监听端口（客户端连接 127.0.0.1:LocalPort 即可访问远程服务）。</summary>
    public int LocalPort { get; }

    private SshTunnel(SshClient client, ForwardedPortLocal port)
    {
        _client = client;
        _port = port;
        LocalPort = (int)port.BoundPort;
    }

    public static async Task<SshTunnel> OpenAsync(SshTunnelConfig cfg, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (string.IsNullOrWhiteSpace(cfg.Host)) throw new InvalidOperationException("SSH 隧道缺少主机地址。");
        if (cfg.RemotePort <= 0) throw new InvalidOperationException("SSH 隧道缺少远程端口。");
        string remoteHost = string.IsNullOrWhiteSpace(cfg.RemoteHost) ? "127.0.0.1" : cfg.RemoteHost;
        uint localPort = cfg.LocalPort <= 0 ? 0 : (uint)cfg.LocalPort;

        var client = new SshClient(CreateConnectionInfo(cfg));
        try
        {
            await Task.Run(() => client.Connect(), cancellationToken).ConfigureAwait(false);
            var port = new ForwardedPortLocal("127.0.0.1", localPort, remoteHost, (uint)cfg.RemotePort);
            client.AddForwardedPort(port);
            port.Start();
            return new SshTunnel(client, port);
        }
        catch
        {
            try { client.Disconnect(); } catch { }
            client.Dispose();
            throw;
        }
    }

    /// <summary>测试 SSH 登录（dbx <c>test_ssh_tunnel</c>）。</summary>
    public static async Task<string> TestAsync(SshTunnelConfig cfg, CancellationToken cancellationToken = default)
    {
        using var client = new SshClient(CreateConnectionInfo(cfg));
        await Task.Run(() => client.Connect(), cancellationToken).ConfigureAwait(false);
        string info = client.ConnectionInfo.ServerVersion ?? "";
        try { client.Disconnect(); } catch { }
        return info;
    }

    internal static ConnectionInfo CreateConnectionInfo(SshTunnelConfig cfg)
    {
        AuthenticationMethod[] methods;
        if (cfg.AuthMethod.Equals("private_key", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(cfg.PrivateKeyPath))
        {
            string path = ExpandTilde(cfg.PrivateKeyPath);
            PrivateKeyFile keyFile = string.IsNullOrEmpty(cfg.Passphrase)
                ? new PrivateKeyFile(path)
                : new PrivateKeyFile(path, cfg.Passphrase);
            methods = [new PrivateKeyAuthenticationMethod(cfg.Username, keyFile)];
        }
        else
        {
            methods = [new PasswordAuthenticationMethod(cfg.Username, cfg.Password ?? "")];
        }
        return new ConnectionInfo(cfg.Host, cfg.Port <= 0 ? SshTunnelConfig.DefaultPort : cfg.Port, cfg.Username, methods)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    internal static string ExpandTilde(string path)
    {
        if (path.Length == 0 || path[0] != '~') return path;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.Length == 1 ? home : Path.Combine(home, path.TrimStart('~', '/', '\\'));
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        try { _port.Stop(); } catch { }
        try { _client.RemoveForwardedPort(_port); } catch { }
        try { _port.Dispose(); } catch { }
        try { _client.Disconnect(); } catch { }
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
