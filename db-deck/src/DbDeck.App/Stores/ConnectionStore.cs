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
        IsOpen = true;
    }

    public void ChooseType(ConnectionTypeDescriptor d)
    {
        if (DbType.Equals(d.DbType, StringComparison.OrdinalIgnoreCase)) return;
        DbType = d.DbType;
        PortText = d.DefaultPort > 0 ? d.DefaultPort.ToString() : string.Empty;
        if (string.IsNullOrEmpty(Username)) Username = d.DefaultUsername ?? string.Empty;
        if (string.IsNullOrEmpty(Database)) Database = d.DefaultDatabase ?? string.Empty;
        ErrorText = string.Empty;
    }

    public void Close()
    {
        IsOpen = false;
        ErrorText = string.Empty;
        TestMessage = string.Empty;
    }

    /// <summary>校验并生成配置；失败时写入 <see cref="ErrorText"/> 并返回 null。</summary>
    public ConnectionConfig? TryBuild(out string? error)
    {
        error = null;
        bool fileDb = DbType.Equals("sqlite", StringComparison.OrdinalIgnoreCase) || DbType.Equals("duckdb", StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(Database))
            return Fail(fileDb ? "数据库文件路径不能为空。" : "数据库名不能为空。", out error);
        int port = 0;
        if (!fileDb && !string.IsNullOrWhiteSpace(PortText))
        {
            if (!int.TryParse(PortText.Trim(), out port) || port is < 0 or > 65535)
                return Fail("端口必须是 1–65535 之间的整数。", out error);
        }
        string name = string.IsNullOrWhiteSpace(Name) ? $"{DbType}://{Database}" : Name.Trim();
        string id = string.IsNullOrWhiteSpace(EditingId) ? Guid.NewGuid().ToString("N") : EditingId;
        ErrorText = string.Empty;
        return new ConnectionConfig
        {
            Id = id,
            Name = name,
            DbType = DbType,
            Host = string.IsNullOrWhiteSpace(Host) ? "127.0.0.1" : Host.Trim(),
            Port = port,
            Database = Database.Trim(),
            Username = Username.Trim(),
            Password = Password,
            SavePassword = SavePassword,
        };
    }

    private ConnectionConfig? Fail(string message, out string? error)
    {
        ErrorText = message;
        error = message;
        return null;
    }
}
