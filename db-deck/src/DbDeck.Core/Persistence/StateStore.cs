using System.Globalization;
using System.Text.Json;
using DbDeck.Core.Models;
using Microsoft.Data.Sqlite;

namespace DbDeck.Core.Persistence;

/// <summary>
/// 本地状态库（对应 dbx <c>persistence/storage.rs</c> + <c>persistence/history.rs</c> + <c>saved_sql.rs</c>）：
/// 用 SQLite 保存连接、应用设置、查询历史、保存的 SQL。
/// </summary>
public sealed class StateStore : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly SecretCodec _secrets;
    private readonly object _gate = new();
    private bool _disposed;

    public string DbPath { get; }

    /// <summary>凭据编解码器（连接级敏感字段如 SQLite 加密密码复用同一密钥加密落盘）。</summary>
    public SecretCodec Secrets => _secrets;

    public StateStore(AppPaths paths, SecretCodec? secrets = null)
        : this($"Data Source={paths.ConfigDbPath};Mode=ReadWriteCreate;Cache=Shared;Pooling=False", paths.ConfigDbPath, secrets ?? SecretCodec.FromKeyFile(Path.Combine(paths.DataDir, "secret.key")))
    {
    }

    private StateStore(string connectionString, string dbPath, SecretCodec secrets)
    {
        DbPath = dbPath;
        _secrets = secrets;
        _conn = new SqliteConnection(connectionString);
        _conn.Open();
        EnsureSchema();
    }

    /// <summary>真实内存库（单元测试/无头测试用，不落盘）。</summary>
    public static StateStore OpenInMemory(SecretCodec? secrets = null) =>
        new("Data Source=:memory:;Pooling=False", ":memory:", secrets ?? new SecretCodec(new byte[32]));

    private void EnsureSchema()
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS connections (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL DEFAULT '',
                    db_type TEXT NOT NULL DEFAULT 'mysql',
                    payload TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS query_history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    connection_id TEXT NOT NULL DEFAULT '',
                    database_name TEXT NOT NULL DEFAULT '',
                    sql TEXT NOT NULL,
                    status TEXT NOT NULL DEFAULT '',
                    execution_time_ms REAL NOT NULL DEFAULT 0,
                    row_count INTEGER NOT NULL DEFAULT 0,
                    executed_at TEXT NOT NULL,
                    error_message TEXT
                );
                CREATE TABLE IF NOT EXISTS saved_sql (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    folder TEXT NOT NULL DEFAULT '',
                    sql TEXT NOT NULL DEFAULT '',
                    connection_id TEXT NOT NULL DEFAULT '',
                    database_name TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
        }
    }

    // ---------- 连接 ----------

    public List<ConnectionConfig> LoadConnections()
    {
        lock (_gate)
        {
            var list = new List<ConnectionConfig>();
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT payload FROM connections ORDER BY rowid";
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                try
                {
                    ConnectionConfig? c = JsonSerializer.Deserialize(r.GetString(0), DbDeckJson.Default.ConnectionConfig);
                    if (c is not null) list.Add(c);
                }
                catch { }
            }
            return list;
        }
    }

    public void SaveConnection(ConnectionConfig config, bool persistPassword)
    {
        ArgumentNullException.ThrowIfNull(config);
        ConnectionConfig toStore = config with { Password = persistPassword ? _secrets.Encrypt(config.Password) : "" };
        string payload = JsonSerializer.Serialize(toStore, DbDeckJson.Default.ConnectionConfig);
        lock (_gate)
        {
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO connections (id, name, db_type, payload) VALUES ($id, $name, $type, $payload)
                ON CONFLICT(id) DO UPDATE SET name = excluded.name, db_type = excluded.db_type, payload = excluded.payload
                """;
            cmd.Parameters.AddWithValue("$id", config.Id);
            cmd.Parameters.AddWithValue("$name", config.Name);
            cmd.Parameters.AddWithValue("$type", config.DbType);
            cmd.Parameters.AddWithValue("$payload", payload);
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteConnection(string id)
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM connections WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public string DecryptPassword(ConnectionConfig stored)
    {
        if (string.IsNullOrEmpty(stored.Password)) return "";
        try { return _secrets.Decrypt(stored.Password); }
        catch { return ""; }
    }

    // ---------- 设置 ----------

    public string? GetSetting(string key)
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM settings WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SetSetting(string key, string value)
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = "INSERT INTO settings (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }
    }

    public AppSettings LoadSettings()
    {
        string? json = GetSetting("app_settings");
        if (string.IsNullOrEmpty(json)) return new AppSettings();
        try { return Services.SettingsService.WithNormalizedDefaults(JsonSerializer.Deserialize(json, DbDeckJson.Default.AppSettings) ?? new AppSettings()); }
        catch { return new AppSettings(); }
    }

    public void SaveSettings(AppSettings settings) =>
        SetSetting("app_settings", JsonSerializer.Serialize(settings, DbDeckJson.Default.AppSettings));

    // ---------- 查询历史 ----------

    public QueryHistoryItem AddHistory(QueryHistoryItem item)
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO query_history (connection_id, database_name, sql, status, execution_time_ms, row_count, executed_at, error_message)
                VALUES ($cid, $db, $sql, $status, $ms, $rows, $at, $err);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$cid", item.ConnectionId);
            cmd.Parameters.AddWithValue("$db", item.Database);
            cmd.Parameters.AddWithValue("$sql", item.Sql);
            cmd.Parameters.AddWithValue("$status", item.Status ?? "");
            cmd.Parameters.AddWithValue("$ms", item.ExecutionTimeMs);
            cmd.Parameters.AddWithValue("$rows", item.RowCount);
            cmd.Parameters.AddWithValue("$at", item.ExecutedAt);
            cmd.Parameters.AddWithValue("$err", (object?)item.ErrorMessage ?? DBNull.Value);
            long id = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            return item with { Id = id };
        }
    }

    public List<QueryHistoryItem> LoadHistory(string? connectionId = null, int limit = 200)
    {
        lock (_gate)
        {
            var list = new List<QueryHistoryItem>();
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = connectionId is null
                ? "SELECT id, connection_id, database_name, sql, status, execution_time_ms, row_count, executed_at, error_message FROM query_history ORDER BY id DESC LIMIT $limit"
                : "SELECT id, connection_id, database_name, sql, status, execution_time_ms, row_count, executed_at, error_message FROM query_history WHERE connection_id = $cid ORDER BY id DESC LIMIT $limit";
            cmd.Parameters.AddWithValue("$limit", limit);
            if (connectionId is not null) cmd.Parameters.AddWithValue("$cid", connectionId);
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new QueryHistoryItem
                {
                    Id = r.GetInt64(0),
                    ConnectionId = r.GetString(1),
                    Database = r.GetString(2),
                    Sql = r.GetString(3),
                    Status = r.GetString(4),
                    ExecutionTimeMs = r.GetDouble(5),
                    RowCount = r.GetInt64(6),
                    ExecutedAt = r.GetString(7),
                    ErrorMessage = r.IsDBNull(8) ? null : r.GetString(8),
                });
            }
            return list;
        }
    }

    public void ClearHistory()
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM query_history";
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteHistoryItem(long id)
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM query_history WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    // ---------- 保存的 SQL ----------

    public List<SavedSqlItem> LoadSavedSql()
    {
        lock (_gate)
        {
            var list = new List<SavedSqlItem>();
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT id, name, folder, sql, connection_id, database_name, created_at, updated_at FROM saved_sql ORDER BY folder, name";
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new SavedSqlItem
                {
                    Id = r.GetString(0),
                    Name = r.GetString(1),
                    Folder = r.GetString(2),
                    Sql = r.GetString(3),
                    ConnectionId = r.GetString(4),
                    Database = r.GetString(5),
                    CreatedAt = r.GetString(6),
                    UpdatedAt = r.GetString(7),
                });
            }
            return list;
        }
    }

    public void SaveSqlItem(SavedSqlItem item)
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO saved_sql (id, name, folder, sql, connection_id, database_name, created_at, updated_at)
                VALUES ($id, $name, $folder, $sql, $cid, $db, $created, $updated)
                ON CONFLICT(id) DO UPDATE SET name = excluded.name, folder = excluded.folder, sql = excluded.sql,
                    connection_id = excluded.connection_id, database_name = excluded.database_name, updated_at = excluded.updated_at
                """;
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$name", item.Name);
            cmd.Parameters.AddWithValue("$folder", item.Folder);
            cmd.Parameters.AddWithValue("$sql", item.Sql);
            cmd.Parameters.AddWithValue("$cid", item.ConnectionId);
            cmd.Parameters.AddWithValue("$db", item.Database);
            cmd.Parameters.AddWithValue("$created", item.CreatedAt);
            cmd.Parameters.AddWithValue("$updated", item.UpdatedAt);
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteSqlItem(string id)
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _conn.CreateCommand();
            cmd.CommandText = "DELETE FROM saved_sql WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _conn.Dispose();
    }
}
