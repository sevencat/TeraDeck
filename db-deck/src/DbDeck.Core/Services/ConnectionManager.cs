using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using DbDeck.Core.Transports;

namespace DbDeck.Core.Services;

/// <summary>
/// 连接管理器（对应 dbx 的 <c>connection_manager.rs</c>）：负责连接配置的加载/保存/删除、
/// 连接生命周期（驱动查找 + SSH 隧道 + 会话持有）以及连接测试。
/// </summary>
public sealed class ConnectionManager : IAsyncDisposable
{
    private readonly DriverRegistry _drivers;
    private readonly Persistence.StateStore _state;
    private readonly Dictionary<string, ActiveConnection> _active = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public ConnectionManager(DriverRegistry drivers, Persistence.StateStore state)
    {
        _drivers = drivers;
        _state = state;
    }

    public DriverRegistry Drivers => _drivers;

    public record ActiveConnection(string Id, ConnectionConfig Config, IDatabaseSession Session, SshTunnel? Tunnel);

    // ---------- 配置持久化 ----------

    public List<ConnectionConfig> ListConfigs()
    {
        List<ConnectionConfig> stored = _state.LoadConnections();
        // 返回解密后的配置（密码明文只在内存中，按 dbx 语义保存在 SavePassword 时加密入库）。
        var list = new List<ConnectionConfig>(stored.Count);
        foreach (ConnectionConfig c in stored)
            list.Add(c with { Password = _state.DecryptPassword(c) });
        return list;
    }

    public ConnectionConfig? GetConfig(string id) => ListConfigs().FirstOrDefault(c => c.Id == id);

    /// <summary>保存连接配置；<paramref name="persistPassword"/> 为 true 时加密保存密码。</summary>
    public ConnectionConfig SaveConfig(ConnectionConfig config, bool? persistPassword = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ConnectionConfig normalized = config with { Id = string.IsNullOrWhiteSpace(config.Id) ? Guid.NewGuid().ToString("N") : config.Id };
        bool persist = persistPassword ?? normalized.SavePassword;
        _state.SaveConnection(normalized with { SavePassword = persist }, persist);
        return normalized;
    }

    public void DeleteConfig(string id)
    {
        lock (_gate) _active.Remove(id);
        _state.DeleteConnection(id);
    }

    // ---------- 连接 ----------

    /// <summary>连接测试：不占用会话表；支持 SSH 隧道（测试结束后关闭隧道）。</summary>
    public async Task<ConnectionTestResult> TestAsync(ConnectionConfig config, CancellationToken cancellationToken = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        SshTunnel? tunnel = null;
        try
        {
            IDatabaseDriver driver = _drivers.Get(config.DbType);
            ConnectionConfig effective = await ResolveTestConfigAsync(config).ConfigureAwait(false);
            (ConnectionEndpoint endpoint, SshTunnel? opened) = await ResolveEndpointAsync(effective, cancellationToken).ConfigureAwait(false);
            tunnel = opened;
            ConnectionTestResult result = await driver.TestConnectionAsync(effective with { Host = endpoint.Host, Port = endpoint.Port }, cancellationToken).ConfigureAwait(false);
            return result with { LatencyMs = sw.Elapsed.TotalMilliseconds };
        }
        catch (Exception ex)
        {
            return new ConnectionTestResult { Success = false, Message = ex.Message, LatencyMs = sw.Elapsed.TotalMilliseconds };
        }
        finally
        {
            if (tunnel is not null) await tunnel.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 连接测试的凭据解析（对应 dbx <c>credentials.rs::restore</c>）：
    /// 调用方显式携带的明文密码优先（编辑器里新输入的密码直接用于测试）；
    /// 调用方未携带密码时，沿用已保存配置（解密后的）密码；若调用方与已保存配置都关闭了
    /// “保存密码”（<see cref="ConnectionConfig.SavePassword"/> 为 false），则视为无密码。
    /// 已保存配置的其它字段用于补齐调用方留空的项。
    /// </summary>
    private Task<ConnectionConfig> ResolveTestConfigAsync(ConnectionConfig config)
    {
        if (string.IsNullOrEmpty(config.Id)) return Task.FromResult(config);
        ConnectionConfig? saved = ListConfigs().FirstOrDefault(c => c.Id == config.Id);
        if (saved is null) return Task.FromResult(config);
        string password = !string.IsNullOrEmpty(config.Password)
            ? config.Password
            : config.SavePassword || saved.SavePassword ? saved.Password : "";
        ConnectionConfig merged = saved with
        {
            Name = string.IsNullOrEmpty(config.Name) ? saved.Name : config.Name,
            Database = string.IsNullOrEmpty(config.Database) ? saved.Database : config.Database,
            Host = string.IsNullOrEmpty(config.Host) ? saved.Host : config.Host,
            Port = config.Port > 0 ? config.Port : saved.Port,
            Username = string.IsNullOrEmpty(config.Username) ? saved.Username : config.Username,
            Password = password,
            AttachedDatabases = config.AttachedDatabases.Count > 0 ? config.AttachedDatabases : saved.AttachedDatabases,
            UrlParams = config.UrlParams ?? saved.UrlParams,
            SavePassword = config.SavePassword || saved.SavePassword,
        };
        return Task.FromResult(merged);
    }

    public async Task<ConnectionResponse> ConnectAsync(ConnectionConfig config, CancellationToken cancellationToken = default)
    {
        string id = config.Id;
        SshTunnel? tunnel = null;
        try
        {
            IDatabaseDriver driver = _drivers.Get(config.DbType);
            (ConnectionEndpoint endpoint, SshTunnel? opened) = await ResolveEndpointAsync(config, cancellationToken).ConfigureAwait(false);
            tunnel = opened;
            IDatabaseSession session = await driver.ConnectAsync(config with { Host = endpoint.Host, Port = endpoint.Port }, endpoint, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_active.TryGetValue(id, out ActiveConnection? prev))
                {
                    _ = prev.Session.DisposeAsync();
                    _ = prev.Tunnel?.DisposeAsync();
                }
                _active[id] = new ActiveConnection(id, config, session, tunnel);
                tunnel = null; // 所有权已转移给会话表
            }
            return new ConnectionResponse { Success = true, Message = "连接成功", ConnectionId = id, ServerVersion = session.ServerVersion };
        }
        catch (Exception ex)
        {
            if (tunnel is not null) await tunnel.DisposeAsync().ConfigureAwait(false);
            return new ConnectionResponse { Success = false, Message = ex.Message, ConnectionId = id };
        }
    }

    public IDatabaseSession? GetSession(string connectionId)
    {
        lock (_gate) return _active.TryGetValue(connectionId, out ActiveConnection? a) ? a.Session : null;
    }

    public bool IsConnected(string connectionId)
    {
        lock (_gate) return _active.TryGetValue(connectionId, out ActiveConnection? a) && a.Session.IsConnected;
    }

    public IReadOnlyList<string> ConnectedIds
    {
        get { lock (_gate) return _active.Keys.ToList(); }
    }

    public async Task DisconnectAsync(string connectionId)
    {
        ActiveConnection? entry;
        lock (_gate)
        {
            if (!_active.Remove(connectionId, out entry)) return;
        }
        try { await entry.Session.DisposeAsync().ConfigureAwait(false); } catch { }
        if (entry.Tunnel is not null) { try { await entry.Tunnel.DisposeAsync().ConfigureAwait(false); } catch { } }
    }

    /// <summary>解析传输层：有启用 SSH 隧道时打开隧道并把 Host/Port 映射到本地端口。</summary>
    private static async Task<(ConnectionEndpoint Endpoint, SshTunnel? Tunnel)> ResolveEndpointAsync(ConnectionConfig config, CancellationToken cancellationToken)
    {
        if (config.IsFileDatabase)
            return (new ConnectionEndpoint { Host = "localhost", Port = 0, FilePath = config.Database }, null);

        SshTunnelConfig? ssh = ResolveSsh(config);
        if (ssh is not null)
        {
            SshTunnelConfig cfg = ssh with
            {
                RemoteHost = string.IsNullOrWhiteSpace(ssh.RemoteHost) ? config.Host : ssh.RemoteHost,
                RemotePort = ssh.RemotePort > 0 ? ssh.RemotePort : config.Port,
            };
            SshTunnel tunnel = await SshTunnel.OpenAsync(cfg, cancellationToken).ConfigureAwait(false);
            return (new ConnectionEndpoint { Host = "127.0.0.1", Port = tunnel.LocalPort, LocalTunnelPort = tunnel.LocalPort }, tunnel);
        }
        return (new ConnectionEndpoint { Host = config.Host, Port = config.Port }, null);
    }

    private static SshTunnelConfig? ResolveSsh(ConnectionConfig config)
    {
        if (config.Ssh is not null && !string.IsNullOrWhiteSpace(config.Ssh.Host)) return config.Ssh;
        foreach (TransportLayerConfig layer in config.TransportLayers)
        {
            if (!layer.Enabled) continue;
            if (layer.Kind.Equals("ssh", StringComparison.OrdinalIgnoreCase) && layer.Ssh is { Host.Length: > 0 } ssh) return ssh;
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        List<ActiveConnection> all;
        lock (_gate)
        {
            all = _active.Values.ToList();
            _active.Clear();
        }
        foreach (ActiveConnection a in all)
        {
            try { await a.Session.DisposeAsync().ConfigureAwait(false); } catch { }
            if (a.Tunnel is not null) { try { await a.Tunnel.DisposeAsync().ConfigureAwait(false); } catch { } }
        }
    }
}
