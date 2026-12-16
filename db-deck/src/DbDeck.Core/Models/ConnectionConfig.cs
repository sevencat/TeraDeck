using System.Text.Json.Serialization;

namespace DbDeck.Core.Models;

/// <summary>
/// 连接类型（对应 dbx 的 <c>DatabaseType</c> 构建期枚举）。字符串 id 使用 dbx 描述符里的 <c>dbType</c>。
/// 这里先列出 dbx 首批支持 + 常见类型；未知类型按自定义/外部驱动处理。
/// </summary>
public enum DatabaseType
{
    Mysql,
    Postgres,
    Sqlite,
    Redis,
    Mongodb,
    SqlServer,
    Elasticsearch,
    Clickhouse,
    Oracle,
    Duckdb,
    Other,
}

/// <summary>SSH 隧道配置（对应 dbx <c>transport_layers[].ssh</c> / <c>ssh_config</c>）。</summary>
public sealed record SshTunnelConfig
{
    public const int DefaultPort = 22;

    public string Host { get; init; } = "";

    public int Port { get; init; } = DefaultPort;

    public string Username { get; init; } = "";

    public string AuthMethod { get; init; } = "password"; // password | private_key | keyboard_interactive

    public string? PrivateKeyPath { get; init; }

    public string? Password { get; init; }

    public string? Passphrase { get; init; }

    /// <summary>本地转发端口（0 表示由程序选择空闲端口）。</summary>
    public int LocalPort { get; init; }

    public string RemoteHost { get; init; } = "127.0.0.1";

    public int RemotePort { get; init; }

    public bool JumpThroughGateway { get; init; }
}

/// <summary>
/// 连接配置（对应 dbx <c>crates/dbx-types/src/models/connection.rs</c> 的 <c>ConnectionConfig</c>）。
/// 字段命名与 dbx 保持一一对应，便于前后端 1:1 复刻。
/// </summary>
public sealed record ConnectionConfig
{
    public required string Id { get; init; }

    public string Name { get; init; } = "";

    public string Note { get; init; } = "";

    /// <summary>dbx <c>db_type</c> 字符串（mysql / postgres / sqlite / redis ...）。</summary>
    public string DbType { get; init; } = "mysql";

    /// <summary>dbx <c>driver_profile</c>（如 mysql、mariadb、oceanbase_mysql、mongodb-legacy）。</summary>
    public string? DriverProfile { get; init; }

    public string? DriverLabel { get; init; }

    public string? Color { get; init; }

    public string Host { get; init; } = "127.0.0.1";

    public int Port { get; init; }

    /// <summary>dbx <c>url_params</c>（原始查询串）。</summary>
    public string UrlParams { get; init; } = "";

    /// <summary>默认数据库；文件型数据库（SQLite/DuckDB）为文件路径。</summary>
    public string Database { get; init; } = "";

    public string? DefaultSchema { get; init; }

    public string Username { get; init; } = "";

    /// <summary>密码。持久化时由密钥存储加密；请求 DTO 中可明文传入。</summary>
    public string Password { get; init; } = "";

    public bool SavePassword { get; init; }

    public SslConfig? Ssl { get; init; }

    public string? CaCertPath { get; init; }

    public string? ClientCertPath { get; init; }

    public string? ClientKeyPath { get; init; }

    /// <summary>dbx 的传输层列表：当前实现 SSH 隧道 + 代理（后续可叠加）。</summary>
    public List<TransportLayerConfig> TransportLayers { get; init; } = new();

    public SshTunnelConfig? Ssh { get; init; }

    public int ConnectTimeoutSecs { get; init; } = 15;

    public int QueryTimeoutSecs { get; init; } = 0;

    public int WriteTimeoutSecs { get; init; } = 0;

    public int IdleTimeoutSecs { get; init; } = 0;

    public int IdleDisconnectSecs { get; init; } = 0;

    public int KeepaliveIntervalSecs { get; init; } = 0;

    public string? InitScript { get; init; }

    public List<string> AttachedDatabases { get; init; } = new();

    public bool ShowSystemSchemas { get; init; }

    public bool ShowSystemDatabases { get; init; }

    public List<string> VisibleDatabases { get; init; } = new();

    public List<string> VisibleSchemas { get; init; } = new();

    public string? AgentJavaOptions { get; init; }

    /// <summary>驱动扩展参数（对应 dbx 按 db_type 的额外字段）。</summary>
    public Dictionary<string, string> Options { get; init; } = new();

    [JsonIgnore]
    public string DbTypeKey => DbType.ToLowerInvariant();

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"{DbType}://{Host}" : Name;

    [JsonIgnore]
    public bool IsFileDatabase => DbTypeKey is "sqlite" or "duckdb" or "rqlite";

    [JsonIgnore]
    public string EffectiveDatabase => IsFileDatabase ? Database : (string.IsNullOrWhiteSpace(Database) ? "" : Database);
}

public enum SslMode
{
    Disable,
    Prefer,
    Require,
    VerifyCa,
    VerifyIdentity,
}

public sealed record SslConfig
{
    public SslMode Mode { get; init; } = SslMode.Disable;
}

/// <summary>传输层配置（dbx <c>TransportLayerConfig</c>）。</summary>
public sealed record TransportLayerConfig
{
    /// <summary>ssh | http_proxy | socks | direct。</summary>
    public string Kind { get; init; } = "ssh";

    public SshTunnelConfig? Ssh { get; init; }

    public bool Enabled { get; init; } = true;
}

/// <summary>连接测试结果（dbx <c>ConnectionTestResult</c>）。</summary>
public sealed record ConnectionTestResult
{
    public bool Success { get; init; }

    public string Message { get; init; } = "";

    public double LatencyMs { get; init; }

    public string? ServerVersion { get; init; }
}

/// <summary>连接响应（dbx <c>ConnectionResponse</c>）。</summary>
public sealed record ConnectionResponse
{
    public bool Success { get; init; }

    public string Message { get; init; } = "";

    public string? ConnectionId { get; init; }

    public string? ServerVersion { get; init; }
}
