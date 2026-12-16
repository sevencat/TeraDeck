using AwAUI.UI;
using DbDeck.App.Services;
using DbDeck.Core.Models;

namespace DbDeck.App.Stores;

/// <summary>连接列表 + 连接/断开状态 + 侧边栏对象树状态（对应 dbx connection store / sidebar）。</summary>
public sealed partial class ConnectionStore : ReactiveStore
{
    private readonly List<ConnectionConfig> _configs = [];
    private readonly HashSet<string> _connected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<TreeItem>> _tables = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _passwords = new(StringComparer.Ordinal);

    [State(0)] public partial int ConfigCount { get; set; }

    [State("")] public partial string SelectedConnectionId { get; set; }

    [State("")] public partial string ActiveTableKey { get; set; }

    [State("")] public partial string ErrorText { get; set; }

    /// <summary>连接版本号：树内容或连接状态变化时递增，通知界面重绘。</summary>
    [State(0)] public partial int TreeVersion { get; set; }

    public IReadOnlyList<ConnectionConfig> Configs => _configs;

    public ConnectionConfig? Selected => _configs.FirstOrDefault(c => c.Id == SelectedConnectionId);

    public bool IsConnected(string connectionId) => _connected.Contains(connectionId);

    public void LoadFromCore()
    {
        _configs.Clear();
        _configs.AddRange(AppServices.Core.Connections.ListConfigs());
        ConfigCount = _configs.Count;
        TreeVersion++;
    }

    public ConnectionConfig Save(ConnectionConfig config, bool persistPassword)
    {
        ConnectionConfig saved = AppServices.Core.Connections.SaveConfig(config, persistPassword);
        _passwords[saved.Id] = saved.Password;
        LoadFromCore();
        return saved;
    }

    public void Delete(string id)
    {
        AppServices.Core.Connections.DeleteConfig(id);
        _configs.RemoveAll(c => c.Id == id);
        _connected.Remove(id);
        _tables.Remove(id);
        ConfigCount = _configs.Count;
        if (SelectedConnectionId == id) SelectedConnectionId = string.Empty;
        TreeVersion++;
    }

    public async Task<ConnectionResponse> ConnectAsync(ConnectionConfig config)
    {
        ErrorText = string.Empty;
        ConnectionConfig effective = config.Password.Length == 0 && _passwords.TryGetValue(config.Id, out string? pw)
            ? config with { Password = pw }
            : config;
        ConnectionResponse resp = await AppServices.Core.Connections.ConnectAsync(effective).ConfigureAwait(false);
        RunOnUi(() =>
        {
            if (resp.Success)
            {
                _connected.Add(config.Id);
                _expanded.Add(TreeKey(config.Id, "root"));
                SelectedConnectionId = config.Id;
                ErrorText = string.Empty;
                _ = LoadTablesAsync(config.Id);
            }
            else
            {
                ErrorText = resp.Message;
            }
            TreeVersion++;
        });
        return resp;
    }

    public async Task DisconnectAsync(string connectionId)
    {
        await AppServices.Core.Connections.DisconnectAsync(connectionId).ConfigureAwait(false);
        RunOnUi(() =>
        {
            _connected.Remove(connectionId);
            _tables.Remove(connectionId);
            TreeVersion++;
        });
    }

    /// <summary>连接后加载表列表（SQLite：sqlite_master 中的 table/view）。</summary>
    public async Task LoadTablesAsync(string connectionId)
    {
        try
        {
            ConnectionConfig? cfg = _configs.FirstOrDefault(c => c.Id == connectionId);
            List<TableInfo> tables = await AppServices.Core.Queries.ListTablesAsync(connectionId, cfg?.Database, null).ConfigureAwait(false);
            var items = new List<TreeItem>(tables.Count);
            foreach (TableInfo t in tables)
            {
                items.Add(new TreeItem
                {
                    Id = $"table:{connectionId}:{t.Name}",
                    Label = t.Name,
                    Kind = string.Equals(t.Type, "view", StringComparison.OrdinalIgnoreCase) ? TreeNodeKind.View : TreeNodeKind.Table,
                    ConnectionId = connectionId,
                    Database = t.Database,
                    ObjectName = t.Name,
                    HasChildren = false,
                });
            }
            RunOnUi(() =>
            {
                _tables[connectionId] = items;
                TreeVersion++;
            });
        }
        catch (Exception ex)
        {
            RunOnUi(() => { ErrorText = ex.Message; TreeVersion++; });
        }
    }

    public IReadOnlyList<TreeItem> TablesOf(string connectionId) =>
        _tables.TryGetValue(connectionId, out List<TreeItem>? list) ? list : [];

    public bool IsExpanded(string key) => _expanded.Contains(key);

    public void ToggleExpand(string key)
    {
        if (!_expanded.Remove(key)) _expanded.Add(key);
        TreeVersion++;
    }

    public static string TreeKey(string connectionId, string part) => connectionId + "|" + part;

    public void SelectConnection(string id)
    {
        SelectedConnectionId = id;
        TreeVersion++;
    }

    public void SetActiveTable(string connectionId, string table)
    {
        ActiveTableKey = connectionId + "|" + table;
        SelectedConnectionId = connectionId;
        TreeVersion++;
    }

    /// <summary>在 UI 线程执行（通过 AppServices.UiDispatcher，无调度器时直接执行）。</summary>
    internal static void RunOnUi(Action action)
    {
        var dispatcher = AppServices.UiDispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) { action(); return; }
        dispatcher.Post(action);
    }
}

/// <summary>连接编辑对话框状态（对应 dbx ConnectionDialog）。</summary>
public sealed partial class ConnectionEditorStore : ReactiveStore
{
    [State(false)] public partial bool IsOpen { get; set; }

    [State("")] public partial string EditingId { get; set; }

    [State("mysql")] public partial string DbType { get; set; }

    [State("")] public partial string Name { get; set; }

    [State("127.0.0.1")] public partial string Host { get; set; }

    [State("")] public partial string PortText { get; set; }

    [State("")] public partial string Username { get; set; }

    [State("")] public partial string Password { get; set; }

    [State("")] public partial string Database { get; set; }

    [State(false)] public partial bool SavePassword { get; set; }

    [State("")] public partial string ErrorText { get; set; }

    [State("")] public partial string TestMessage { get; set; }

    [State(false)] public partial bool Testing { get; set; }

    // ---- dbx ConnectionDialog 扩展状态 ----

    /// <summary>select = 数据库类型选择（选择器）；config = 连接配置表单。</summary>
    [State("config")] public partial string DialogStep { get; set; }

    [State("connection")] public partial string ConfigTab { get; set; }

    [State("icon")] public partial string PickerView { get; set; }

    [State("sql")] public partial string PickerCategory { get; set; }

    [State("")] public partial string PickerSearch { get; set; }

    /// <summary>收藏的类型（dbx 的 favorites 分类；仅本次运行内保存）。</summary>
    public List<string> FavoriteDbTypes { get; } = new();

    [State("")] public partial string Note { get; set; }

    [State("")] public partial string Color { get; set; }

    [State("")] public partial string UrlParams { get; set; }

    [State("")] public partial string InitScript { get; set; }

    [State("")] public partial string DefaultSchema { get; set; }

    [State(15)] public partial int ConnectTimeoutSecs { get; set; }

    [State(0)] public partial int QueryTimeoutSecs { get; set; }

    [State(0)] public partial int WriteTimeoutSecs { get; set; }

    [State(0)] public partial int IdleTimeoutSecs { get; set; }

    [State(0)] public partial int IdleDisconnectSecs { get; set; }

    [State(0)] public partial int KeepaliveIntervalSecs { get; set; }

    [State(false)] public partial bool ShowSystemSchemas { get; set; }

    [State(false)] public partial bool ShowSystemDatabases { get; set; }

    // TLS / SSL
    [State(false)] public partial bool TlsEnabled { get; set; }

    /// <summary>MySQL / MariaDB 的 TLS 模式：disabled | preferred | required | verify_ca | verify_identity。</summary>
    [State("preferred")] public partial string MysqlTlsMode { get; set; }

    /// <summary>PostgreSQL 的 TLS 模式：disable | prefer | require | verify-ca | verify-full。</summary>
    [State("disable")] public partial string PostgresTlsMode { get; set; }

    [State(false)] public partial bool PostgresLegacyTls { get; set; }

    [State("")] public partial string CaCertPath { get; set; }

    [State("")] public partial string ClientCertPath { get; set; }

    [State("")] public partial string ClientKeyPath { get; set; }

    [State(false)] public partial bool MysqlCleartextPasswordAuth { get; set; }

    [State(false)] public partial bool RedisTlsInsecure { get; set; }

    // 传输层（dbx transport_layers）：当前支持 SSH 层，其余类型保留为占位
    [State(false)] public partial bool SshEnabled { get; set; }

    [State("")] public partial string SshHost { get; set; }

    [State("22")] public partial string SshPortText { get; set; }

    [State("")] public partial string SshUsername { get; set; }

    /// <summary>UI 登录方式：password | key | key+password | agent | none（对应 dbx sshAuthMethod）。</summary>
    [State("password")] public partial string SshAuthMethod { get; set; }

    [State("")] public partial string SshPrivateKeyPath { get; set; }

    [State("")] public partial string SshPassphrase { get; set; }

    [State("")] public partial string SshPassword { get; set; }

    [State("")] public partial string SshLocalPortText { get; set; }

    [State(false)] public partial bool SshExposeLan { get; set; }

    [State("")] public partial string SshProxyCommand { get; set; }

    [State("")] public partial string SshConnectTimeoutText { get; set; }

    [State("")] public partial string SshErrorMessage { get; set; }

    [State("")] public partial string SshTestMessage { get; set; }

    [State(false)] public partial bool SshTesting { get; set; }

    [State("")] public partial string ConnectionUrlInput { get; set; }

    [State(false)] public partial bool ShowNote { get; set; }

    [State("")] public partial string SqliteCipherKey { get; set; }

    [State("")] public partial string SqliteExtensions { get; set; }

    /// <summary>编辑已有连接时从持久化 Options 解密出的 SQLite 加密密码（用于判断用户是否改动）。</summary>
    string _loadedCipher = "";

    [State("")] public partial string SshLayerName { get; set; }

    /// <summary>从已保存配置恢复时的原始完整记录（编辑时保留未在界面暴露的字段）。</summary>
    ConnectionConfig? _baseline;

    public void OpenNew(string defaultDriver, IReadOnlyList<ConnectionTypeDescriptor> types)
    {
        ConnectionTypeDescriptor? d = types.FirstOrDefault(t => t.DbType == defaultDriver) ?? types.FirstOrDefault();
        EditingId = string.Empty;
        DbType = d?.DbType ?? "mysql";
        Name = string.Empty;
        Host = "127.0.0.1";
        PortText = d is { DefaultPort: > 0 } ? d.DefaultPort.ToString() : string.Empty;
        Username = d?.DefaultUsername ?? string.Empty;
        Password = string.Empty;
        Database = d?.LocalFile == true ? string.Empty : (d?.DefaultDatabase ?? string.Empty);
        SavePassword = false;
        ErrorText = string.Empty;
        TestMessage = string.Empty;
        _baseline = null;
        ResetExtendedFields();
        // dbx：新连接从数据库类型选择器开始（对话框重置时 dialogStep='select'、selectedDbCategory='sql'）。
        DialogStep = "select";
        ConfigTab = "connection";
        PickerSearch = string.Empty;
        PickerCategory = CategoryForType(d?.DbType ?? "mysql");
        ConnectionUrlInput = string.Empty;
        IsOpen = true;
    }

    public void OpenEdit(ConnectionConfig c)
    {
        EditingId = c.Id;
        DbType = c.DbType;
        Name = c.Name;
        Host = c.Host;
        PortText = c.Port > 0 ? c.Port.ToString() : string.Empty;
        Username = c.Username;
        Password = c.Password;
        Database = c.Database;
        SavePassword = c.SavePassword;
        ErrorText = string.Empty;
        TestMessage = string.Empty;
        _baseline = c;
        ResetExtendedFields();
        Note = c.Note ?? string.Empty;
        Color = c.Color ?? string.Empty;
        UrlParams = c.UrlParams ?? string.Empty;
        InitScript = c.InitScript ?? string.Empty;
        DefaultSchema = c.DefaultSchema ?? string.Empty;
        ConnectTimeoutSecs = c.ConnectTimeoutSecs;
        QueryTimeoutSecs = c.QueryTimeoutSecs;
        WriteTimeoutSecs = c.WriteTimeoutSecs;
        IdleTimeoutSecs = c.IdleTimeoutSecs;
        IdleDisconnectSecs = c.IdleDisconnectSecs;
        KeepaliveIntervalSecs = c.KeepaliveIntervalSecs;
        ShowSystemSchemas = c.ShowSystemSchemas;
        ShowSystemDatabases = c.ShowSystemDatabases;
        CaCertPath = c.CaCertPath ?? string.Empty;
        ClientCertPath = c.ClientCertPath ?? string.Empty;
        ClientKeyPath = c.ClientKeyPath ?? string.Empty;
        MysqlTlsMode = c.DbTypeKey is "postgres" ? "disable" : (c.Ssl?.Mode ?? SslMode.Prefer) switch
        {
            SslMode.Disable => "disabled",
            SslMode.Require => "required",
            SslMode.VerifyCa => "verify_ca",
            SslMode.VerifyIdentity => "verify_identity",
            _ => "preferred",
        };
        PostgresTlsMode = (c.Ssl?.Mode ?? SslMode.Disable) switch
        {
            SslMode.Disable => "disable",
            SslMode.Prefer => "prefer",
            SslMode.Require => "require",
            SslMode.VerifyCa => "verify-ca",
            SslMode.VerifyIdentity => "verify-full",
            _ => "disable",
        };
        TlsEnabled = c.Ssl is { Mode: not SslMode.Disable };
        PostgresLegacyTls = c.UrlParams?.Contains("dbx_legacy_tls=true", StringComparison.OrdinalIgnoreCase) == true;
        ShowNote = c.Options.TryGetValue("showNote", out string? showNote) && showNote.Equals("true", StringComparison.OrdinalIgnoreCase);
        c.Options.TryGetValue("sqliteCipherKey", out string? cipher);
        if (c.Options.TryGetValue("sqliteCipherKeyEnc", out string? cipherEnc) && !string.IsNullOrEmpty(cipherEnc))
        {
            try { cipher = AppServices.Core.State.Secrets.Decrypt(cipherEnc); } catch { }
        }
        bool runtimeOnly = c.Options.TryGetValue("sqliteCipherKeyRuntimeOnly", out string? rt) && rt == "true";
        SqliteCipherKey = runtimeOnly ? string.Empty : cipher ?? string.Empty;
        _loadedCipher = runtimeOnly ? string.Empty : cipher ?? string.Empty;
        c.Options.TryGetValue("sqliteExtensions", out string? exts);
        SqliteExtensions = exts ?? string.Empty;
        SshTunnelConfig? ssh = c.Ssh ?? enabledLayerSsh(c);
        if (ssh is not null && !string.IsNullOrWhiteSpace(ssh.Host))
        {
            SshEnabled = true;
            foreach (TransportLayerConfig layer in c.TransportLayers)
                if (layer.Kind.Equals("ssh", StringComparison.OrdinalIgnoreCase) && layer.Enabled && (ReferenceEquals(layer.Ssh, ssh) || (c.Ssh is not null && c.Ssh.Host.Equals(layer.Ssh?.Host, StringComparison.OrdinalIgnoreCase) && c.Ssh.Port == layer.Ssh?.Port))) { SshLayerName = string.Empty; break; }
            SshHost = ssh.Host;
            SshPortText = ssh.Port.ToString();
            SshUsername = ssh.Username;
            SshAuthMethod = ssh.AuthMethod switch
            {
                "private_key" => string.IsNullOrWhiteSpace(ssh.Passphrase) ? "key" : "key+password",
                "none" => "none",
                "agent" => "agent",
                _ => "password",
            };
            SshPassword = ssh.Password ?? string.Empty;
            SshPassphrase = ssh.Passphrase ?? string.Empty;
            SshPrivateKeyPath = ssh.PrivateKeyPath ?? string.Empty;
            SshLocalPortText = ssh.LocalPort > 0 ? ssh.LocalPort.ToString() : string.Empty;
        }
        // dbx：编辑已有连接直接进入配置步骤。
        DialogStep = "config";
        ConfigTab = "connection";
        PickerSearch = string.Empty;
        PickerCategory = CategoryForType(c.DbType);
        ConnectionUrlInput = string.Empty;
        IsOpen = true;
    }

    static SshTunnelConfig? enabledLayerSsh(ConnectionConfig c)
    {
        foreach (TransportLayerConfig layer in c.TransportLayers)
            if (layer.Enabled && layer.Kind.Equals("ssh", StringComparison.OrdinalIgnoreCase) && layer.Ssh is { Host.Length: > 0 } s) return s;
        return null;
    }

    void ResetExtendedFields()
    {
        Note = string.Empty;
        Color = string.Empty;
        UrlParams = string.Empty;
        InitScript = string.Empty;
        DefaultSchema = string.Empty;
        ConnectTimeoutSecs = 15;
        QueryTimeoutSecs = 0;
        WriteTimeoutSecs = 0;
        IdleTimeoutSecs = 0;
        IdleDisconnectSecs = 0;
        KeepaliveIntervalSecs = 0;
        ShowSystemSchemas = false;
        ShowSystemDatabases = false;
        TlsEnabled = false;
        MysqlTlsMode = "preferred";
        PostgresTlsMode = "disable";
        PostgresLegacyTls = false;
        CaCertPath = string.Empty;
        ClientCertPath = string.Empty;
        ClientKeyPath = string.Empty;
        MysqlCleartextPasswordAuth = false;
        RedisTlsInsecure = false;
        SshEnabled = false;
        SshHost = string.Empty;
        SshPortText = "22";
        SshUsername = string.Empty;
        SshAuthMethod = "password";
        SshPrivateKeyPath = string.Empty;
        SshPassphrase = string.Empty;
        SshPassword = string.Empty;
        SshLocalPortText = string.Empty;
        SshExposeLan = false;
        SshProxyCommand = string.Empty;
        SshConnectTimeoutText = string.Empty;
        SshErrorMessage = string.Empty;
        SshTestMessage = string.Empty;
        SshTesting = false;
        ShowNote = false;
        SqliteCipherKey = string.Empty;
        SqliteExtensions = string.Empty;
        SshLayerName = string.Empty;
        _loadedCipher = "";
    }

    public void ChooseType(ConnectionTypeDescriptor d)
    {
        if (DbType.Equals(d.DbType, StringComparison.OrdinalIgnoreCase)) return;
        DbType = d.DbType;
        PortText = d.DefaultPort > 0 ? d.DefaultPort.ToString() : string.Empty;
        if (string.IsNullOrEmpty(Username)) Username = d.DefaultUsername ?? string.Empty;
        Database = d.LocalFile ? string.Empty : (d.DefaultDatabase ?? string.Empty);
        ErrorText = string.Empty;
        TestMessage = string.Empty;
    }

    // ---- 选择器 / 步骤切换（对应 dbx selectDbTypeFromPicker / goToConnectionStep / backToDatabasePicker）----

    public bool EditMode => !string.IsNullOrEmpty(EditingId);

    public void SelectDbTypeFromPicker(string dbType)
    {
        if (!EditMode && DbType.Equals(dbType, StringComparison.OrdinalIgnoreCase)) return;
        if (_baseline is not null && EditingId.Length > 0 && DbType.Equals(dbType, StringComparison.OrdinalIgnoreCase)) return;
        string? oldHost = Host;
        string? oldPort = PortText;
        bool switching = !DbType.Equals(dbType, StringComparison.OrdinalIgnoreCase);
        DbType = dbType;
        if (switching)
        {
            ConnectionTypeDescriptor? d = null;
            try { d = AppServices.Core.ConnectionTypes.Find(dbType); } catch { }
            if (d is not null)
            {
                PortText = d.DefaultPort > 0 ? d.DefaultPort.ToString() : string.Empty;
                if (string.IsNullOrEmpty(Username)) Username = d.DefaultUsername ?? string.Empty;
                Database = d.LocalFile ? string.Empty : (d.DefaultDatabase ?? string.Empty);
            }
            else
            {
                PortText = string.Empty;
            }
        }
        ErrorText = string.Empty;
        TestMessage = string.Empty;
    }

    public void GoToConnectionStep(string? dbType = null)
    {
        string target = string.IsNullOrEmpty(dbType) ? DbType : dbType;
        if (!DbType.Equals(target, StringComparison.OrdinalIgnoreCase))
        {
            SelectDbTypeFromPicker(target);
            DbType = target;
        }
        DialogStep = "config";
        ConfigTab = "connection";
        PickerSearch = string.Empty;
        ErrorText = string.Empty;
        TestMessage = string.Empty;
    }

    public void BackToDatabasePicker()
    {
        PickerCategory = CategoryForType(DbType);
        DialogStep = "select";
        ErrorText = string.Empty;
        TestMessage = string.Empty;
    }

    public void SelectCategory(string category)
    {
        PickerCategory = category;
        PickerSearch = string.Empty;
    }

    public void ToggleFavorite(string dbType)
    {
        int i = FavoriteDbTypes.FindIndex(x => x.Equals(dbType, StringComparison.OrdinalIgnoreCase));
        if (i >= 0) FavoriteDbTypes.RemoveAt(i); else FavoriteDbTypes.Add(dbType);
        ErrorText = ErrorText;
    }

    public bool IsFavorite(string dbType) => FavoriteDbTypes.Any(x => x.Equals(dbType, StringComparison.OrdinalIgnoreCase));

    public bool SupportsMysqlTls => DbType.Equals("mysql", StringComparison.OrdinalIgnoreCase) || DbType.Equals("mariadb", StringComparison.OrdinalIgnoreCase);

    public bool SupportsPostgresTls => DbType.Equals("postgres", StringComparison.OrdinalIgnoreCase);

    public bool SupportsRedisTls => DbType.Equals("redis", StringComparison.OrdinalIgnoreCase);

    public bool SupportsTlsTab => SupportsMysqlTls || SupportsPostgresTls || SupportsRedisTls;

    public bool CanUseTransportLayers => DbType.Equals("mysql", StringComparison.OrdinalIgnoreCase) || DbType.Equals("mariadb", StringComparison.OrdinalIgnoreCase)
        || DbType.Equals("postgres", StringComparison.OrdinalIgnoreCase) || DbType.Equals("redis", StringComparison.OrdinalIgnoreCase)
        || DbType.Equals("sqlite", StringComparison.OrdinalIgnoreCase);

    public bool SupportsInitScript => DbType.Equals("sqlite", StringComparison.OrdinalIgnoreCase) || DbType.Equals("duckdb", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 选择器分类归属（与 dbx <c>CONNECTION_PICKER_OPTIONS[].category</c> 对齐）。
    /// App 侧渲染也调用此方法，避免两份映射漂移导致某些类型在选择器中不可见。
    /// </summary>
    public static string CategoryForType(string dbType) => dbType.ToLowerInvariant() switch
    {
        "cache" or "cockroachdb" or "custom_mysql" or "custom_postgres" or "db2" or "dolt" or "firebird" or "informix" or "iris" or "jdbcx"
            or "mariadb" or "mysql" or "oracle" or "postgres" or "spanner" or "sqlserver" => "sql",
        "bigquery" or "clickhouse" or "cloudberry" or "databend" or "databricks" or "doris" or "dremio" or "exasol" or "hive" or "ignite" or "ignite3"
            or "impala" or "kylin" or "kyuubi" or "presto" or "prestosql" or "presosql" or "redshift" or "salesforce" or "saphana" or "selectdb"
            or "snowflake" or "spark" or "starrocks" or "teradata" or "trino" or "vertica" => "analytics",
        "argo" or "dm" or "gaussdb" or "gbase" or "goldendb" or "greatsql" or "highgo" or "kingbase" or "kwdb" or "oceanbase" or "opengauss" or "opentenbase"
            or "oscar" or "polardb" or "sundb" or "tdsql" or "tidb" or "transwarp-inceptor" or "uxdb" or "vastbase" or "xugu" or "yashandb" => "domestic",
        "access" or "cloudflare-d1" or "duckdb" or "h2" or "rqlite" or "sqlite" or "turso" => "lightweight",
        "cassandra" or "couchdb" or "dynamodb" or "easysearch" or "elasticsearch" or "hbase" or "manticoresearch" or "meilisearch" or "mongodb" or "redis"
            or "solr" or "valkey" => "document",
        "chromadb" or "milvus" or "nebula" or "neo4j" or "qdrant" or "weaviate" => "graph_ai",
        "cnosdb" or "influxdb" or "influxdb3" or "iotdb" or "questdb" or "tdengine" or "victoriametrics" => "timeseries",
        "kafka" or "mq" or "mqtt" or "rabbitmq" or "rocketmq" => "mq",
        "consul" or "etcd" or "nacos" or "zookeeper" => "registry_config",
        _ => "lightweight",
    };

    public static string PickerCategoryTitle(string key) => key switch
    {
        "favorites" => "常用",
        "sql" => "关系型数据库",
        "analytics" => "数仓分析",
        "domestic" => "国产数据库",
        "lightweight" => "轻量数据库",
        "document" or "nosql" => "文档/缓存/检索",
        "graph_ai" => "图谱/向量",
        "timeseries" => "时序数据库",
        "mq" => "消息队列",
        "registry_config" => "注册与配置",
        _ => "其他",
    };

    public void Close()
    {
        IsOpen = false;
        ErrorText = string.Empty;
        TestMessage = string.Empty;
        SshErrorMessage = string.Empty;
        SshTestMessage = string.Empty;
    }

    /// <summary>校验并生成配置；失败时写入 <see cref="ErrorText"/> 并返回 null。</summary>
    public ConnectionConfig? TryBuild(out string? error)
    {
        error = null;
        bool fileDb = DbType.Equals("sqlite", StringComparison.OrdinalIgnoreCase) || DbType.Equals("duckdb", StringComparison.OrdinalIgnoreCase);
        bool redis = DbType.Equals("redis", StringComparison.OrdinalIgnoreCase);
        bool mysql = DbType.Equals("mysql", StringComparison.OrdinalIgnoreCase) || DbType.Equals("mariadb", StringComparison.OrdinalIgnoreCase);
        if (redis)
        {
            string dbText = Database.Trim();
            if (dbText.Length > 0 && (!int.TryParse(dbText, out int dbIndex) || dbIndex < 0))
                return Fail("Redis 的数据库必须是大于等于 0 的整数编号（如 0）。", out error);
        }
        else if (string.IsNullOrWhiteSpace(Database))
        {
            // SQLite/DuckDB 必须给出文件路径；MySQL 允许留空（使用服务器默认库）；其他类型仍要求填写数据库。
            if (fileDb)
                return Fail("数据库文件路径不能为空。", out error);
            if (!mysql)
                return Fail("数据库名不能为空。", out error);
        }
        int port = 0;
        if (!fileDb && !string.IsNullOrWhiteSpace(PortText))
        {
            if (!int.TryParse(PortText.Trim(), out port) || port is < 0 or > 65535)
                return Fail("端口必须是 1–65535 之间的整数。", out error);
        }
        // ---- TLS 校验与映射（对应 dbx mysqlTlsMode / postgresSslMode / redis ClientCertPairRequired）----
        SslConfig? ssl = null;
        if (SupportsMysqlTls)
        {
            ssl = new SslConfig
            {
                Mode = MysqlTlsMode switch
                {
                    "disabled" => SslMode.Disable,
                    "required" => SslMode.Require,
                    "verify_ca" => SslMode.VerifyCa,
                    "verify_identity" => SslMode.VerifyIdentity,
                    _ => SslMode.Prefer,
                },
            };
        }
        else if (SupportsPostgresTls)
        {
            ssl = new SslConfig
            {
                Mode = PostgresTlsMode switch
                {
                    "prefer" => SslMode.Prefer,
                    "require" => SslMode.Require,
                    "verify-ca" => SslMode.VerifyCa,
                    "verify-full" => SslMode.VerifyIdentity,
                    _ => SslMode.Disable,
                },
            };
        }
        else if (SupportsRedisTls)
        {
            ssl = new SslConfig { Mode = TlsEnabled ? SslMode.Require : SslMode.Disable };
        }

        if (!string.IsNullOrWhiteSpace(ClientCertPath) ^ !string.IsNullOrWhiteSpace(ClientKeyPath))
        {
            if (SupportsMysqlTls) return Fail("MySQL 要求 mTLS 时，客户端证书和私钥必须一起填写。", out error);
            if (SupportsPostgresTls) return Fail("PostgreSQL 要求 mTLS 时，客户端证书和私钥必须一起填写。", out error);
            if (SupportsRedisTls) return Fail("Redis TLS 客户端证书和私钥必须同时配置", out error);
            return Fail("客户端证书和私钥必须一起填写。", out error);
        }

        // ---- SSH 层校验（对应 dbx sshHopInvalidHost / sshHopInvalidPort）----
        SshTunnelConfig? ssh = null;
        if (SshEnabled)
        {
            if (string.IsNullOrWhiteSpace(SshHost))
                return Fail("第 1 层：SSH 主机不能为空", out error);
            int sshPort = SshTunnelConfig.DefaultPort;
            if (!string.IsNullOrWhiteSpace(SshPortText) && (!int.TryParse(SshPortText.Trim(), out sshPort) || sshPort is < 1 or > 65535))
                return Fail("第 1 层：SSH 端口必须在 1 到 65535 之间", out error);
            int localPort = 0;
            if (!string.IsNullOrWhiteSpace(SshLocalPortText) && (!int.TryParse(SshLocalPortText.Trim(), out localPort) || localPort is < 0 or > 65535))
                return Fail("端口必须是 1–65535 之间的整数。", out error);
            string auth = SshAuthMethod switch
            {
                "key" or "key+password" => "private_key",
                "none" => "none",
                "agent" => "agent",
                _ => "password",
            };
            ssh = new SshTunnelConfig
            {
                Host = SshHost.Trim(),
                Port = sshPort,
                Username = SshUsername.Trim(),
                AuthMethod = auth,
                PrivateKeyPath = string.IsNullOrWhiteSpace(SshPrivateKeyPath) ? null : SshPrivateKeyPath.Trim(),
                Password = string.IsNullOrEmpty(SshPassword) ? null : SshPassword,
                Passphrase = string.IsNullOrEmpty(SshPassphrase) ? null : SshPassphrase,
                LocalPort = localPort,
                RemoteHost = string.IsNullOrWhiteSpace(Host) ? "127.0.0.1" : Host.Trim(),
                RemotePort = port,
            };
        }

        string name = string.IsNullOrWhiteSpace(Name) ? (redis ? $"{DbType}://{Host}:{(port > 0 ? port : 6379)}/{Database.Trim()}" : $"{DbType}://{Database}") : Name.Trim();
        string id = string.IsNullOrWhiteSpace(EditingId) ? Guid.NewGuid().ToString("N") : EditingId;
        ErrorText = string.Empty;

        var layers = new List<TransportLayerConfig>();
        if (ssh is not null) layers.Add(new TransportLayerConfig { Kind = "ssh", Ssh = ssh, Enabled = true });
        else if (_baseline is not null) layers.AddRange(_baseline.TransportLayers.Where(l => !l.Kind.Equals("ssh", StringComparison.OrdinalIgnoreCase)));

        string effectiveUrlParams = UrlParams.Trim();
        if (SupportsPostgresTls && PostgresLegacyTls) effectiveUrlParams = JoinUrlParam(effectiveUrlParams, "dbx_legacy_tls=true");
        if (SupportsRedisTls && RedisTlsInsecure) effectiveUrlParams = JoinUrlParam(effectiveUrlParams, "insecure=true");
        ConnectionConfig baseline = _baseline ?? new ConnectionConfig { Id = id };
        // 驱动扩展参数：连接级 UI 选项（dbx 中不落库或走独立通道的项）保存在 Options 中。
        var options = new Dictionary<string, string>(baseline.Options);
        if (ShowNote) options["showNote"] = "true"; else options.Remove("showNote");
        if (SupportsInitScript && !string.IsNullOrWhiteSpace(SqliteExtensions)) options["sqliteExtensions"] = SqliteExtensions.Trim(); else options.Remove("sqliteExtensions");
        options.Remove("sqliteCipherKey");
        options.Remove("sqliteCipherKeyEnc");
        options.Remove("sqliteCipherKeyRuntimeOnly");
        bool hadPersistedCipher = _baseline is not null
            && (_baseline.Options.ContainsKey("sqliteCipherKey") || _baseline.Options.ContainsKey("sqliteCipherKeyEnc"));
        if (SupportsInitScript && !string.IsNullOrEmpty(SqliteCipherKey))
        {
            // 勾选“保存密码”时加密落盘；未勾选时——新连接仅保留在本次运行内存中（不落盘，退出后清除），
            // 编辑已有密文的连接且未改动时保持原密文，改动后清除旧密文并仅在本会话内存中保留新值。
            if (SavePassword) options["sqliteCipherKeyEnc"] = EncryptionOf(SqliteCipherKey);
            else if (hadPersistedCipher && string.Equals(SqliteCipherKey, _loadedCipher, StringComparison.Ordinal))
            {
                if (_baseline!.Options.TryGetValue("sqliteCipherKeyEnc", out string? enc) && enc.Length > 0) options["sqliteCipherKeyEnc"] = enc;
                else if (_baseline.Options.TryGetValue("sqliteCipherKey", out string? raw)) options["sqliteCipherKey"] = raw;
            }
            else options["sqliteCipherKeyRuntimeOnly"] = "true";
        }
        else if (_baseline is not null && _baseline.Options.TryGetValue("sqliteCipherKeyRuntimeOnly", out string? pending))
            options["sqliteCipherKeyRuntimeOnly"] = pending;

        return baseline with
        {
            Id = id,
            Name = name,
            Note = Note.Trim(),
            DbType = DbType,
            Host = string.IsNullOrWhiteSpace(Host) ? "127.0.0.1" : Host.Trim(),
            Port = port,
            Database = Database.Trim(),
            Username = Username.Trim(),
            Password = Password,
            SavePassword = SavePassword,
            Color = string.IsNullOrWhiteSpace(Color) ? null : Color.Trim(),
            UrlParams = effectiveUrlParams,
            DefaultSchema = string.IsNullOrWhiteSpace(DefaultSchema) ? null : DefaultSchema.Trim(),
            Ssl = ssl,
            CaCertPath = string.IsNullOrWhiteSpace(CaCertPath) ? null : CaCertPath.Trim(),
            ClientCertPath = string.IsNullOrWhiteSpace(ClientCertPath) ? null : ClientCertPath.Trim(),
            ClientKeyPath = string.IsNullOrWhiteSpace(ClientKeyPath) ? null : ClientKeyPath.Trim(),
            TransportLayers = layers,
            Ssh = ssh,
            Options = options,
            ConnectTimeoutSecs = ConnectTimeoutSecs > 0 ? ConnectTimeoutSecs : 15,
            QueryTimeoutSecs = Math.Max(0, QueryTimeoutSecs),
            WriteTimeoutSecs = Math.Max(0, WriteTimeoutSecs),
            IdleTimeoutSecs = Math.Max(0, IdleTimeoutSecs),
            IdleDisconnectSecs = Math.Max(0, IdleDisconnectSecs),
            KeepaliveIntervalSecs = Math.Max(0, KeepaliveIntervalSecs),
            InitScript = string.IsNullOrWhiteSpace(InitScript) ? null : InitScript,
            ShowSystemSchemas = ShowSystemSchemas,
            ShowSystemDatabases = ShowSystemDatabases,
        };
    }

    static string EncryptionOf(string plain)
    {
        try { return AppServices.Core.State.Secrets.Encrypt(plain); } catch { return plain; }
    }

    static string JoinUrlParam(string existing, string pair)
    {
        if (string.IsNullOrEmpty(existing)) return pair;
        return existing.Contains(pair, StringComparison.OrdinalIgnoreCase) ? existing : existing + "&" + pair;
    }

    private ConnectionConfig? Fail(string message, out string? error)
    {
        ErrorText = message;
        error = message;
        return null;
    }
}
