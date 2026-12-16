using System.Diagnostics;
using System.Globalization;
using System.Text;
using DbDeck.Core.Models;
using Microsoft.Data.Sqlite;

namespace DbDeck.Core.Drivers;

/// <summary>SQLite 驱动（对应 dbx <c>dbx-drivers/src/db/sqlite.rs</c>），本地文件数据库。</summary>
public sealed class SqliteDriver : IDatabaseDriver
{
    public string DbType => "sqlite";

    public string Name => "SQLite";

    public async Task<ConnectionTestResult> TestConnectionAsync(ConnectionConfig config, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await using var session = await ConnectAsync(config, BuildEndpoint(config), cancellationToken).ConfigureAwait(false);
            return new ConnectionTestResult { Success = true, Message = "连接成功", LatencyMs = sw.Elapsed.TotalMilliseconds, ServerVersion = session.ServerVersion };
        }
        catch (Exception ex)
        {
            return new ConnectionTestResult { Success = false, Message = ex.Message, LatencyMs = sw.Elapsed.TotalMilliseconds };
        }
    }

    public static ConnectionEndpoint BuildEndpoint(ConnectionConfig config)
    {
        string path = config.Database;
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("SQLite 需要指定数据库文件路径。");
        path = SqlitePaths.ExpandTilde(path);
        if (!SqlitePaths.IsMemoryDatabasePath(path)
            && !path.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            && !SqlitePaths.IsNetworkPath(path))
        {
            string full = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            path = full;
        }
        return new ConnectionEndpoint { FilePath = path };
    }

    public async Task<IDatabaseSession> ConnectAsync(ConnectionConfig config, ConnectionEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        string path = string.IsNullOrWhiteSpace(endpoint.FilePath) ? BuildEndpoint(config).FilePath! : endpoint.FilePath!;
        bool isMemory = SqlitePaths.IsMemoryDatabasePath(path);
        string? cipherKey = string.IsNullOrEmpty(config.Password) ? null : config.Password;
        bool encrypted = cipherKey is not null;
        bool createIfMissing = SqlitePaths.ShouldCreateIfMissing(path);
        cancellationToken.ThrowIfCancellationRequested();

        // 1:1 对应 open_sqlite_handle 顺序：加密能力 → 文件校验 → 存在文件头校验 → 加密尝试。
        if (encrypted)
        {
            // 本构建未编译 SQLCipher 特性，与 dbx 非 feature 构建一致直接报错。
            SqliteCompat.EnsureEncryptionAvailable(true);
        }
        if (!isMemory && !createIfMissing)
            SqlitePaths.ValidateFilePath(path, SqlitePaths.IsNetworkPath);
        if (!isMemory && createIfMissing)
            SqlitePaths.EnsureParentDir(path);
        if (!isMemory && !SqlitePaths.IsNetworkPath(path) && !encrypted)
            SqlitePaths.ValidateExistingSqliteFile(path.Split('?', '#')[0]);
        ValidatePersistentAttachments(path, config.Password ?? "", config.AttachedDatabases.Count > 0);

        string openPath = !isMemory && SqlitePaths.IsNetworkPath(path) ? SqlitePaths.NetworkPathUri(path) : path;
        string uriQuery = SqlitePaths.ExtractUriQuery(path);
        List<SqliteExtensionSpec> extensions = SqliteCompat.ParseExtensionSpecs(config.UrlParams)
            .Select(e => e with { Path = SqlitePaths.ExpandTilde(e.Path) })
            .ToList();

        SqliteConnection? conn = null;
        Exception? lastError = null;
        foreach (int compatibility in SqliteCompat.CipherAttempts(encrypted, createIfMissing))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = new SqliteConnection(BuildConnectionString(openPath, isMemory, createIfMissing, uriQuery));
            try
            {
                candidate.Open();
                SqliteCompat.ApplyCipherKey(candidate, cipherKey, compatibility);
                SqliteCompat.ConfigureBusyTimeout(candidate);
                SqliteCompat.LoadExtensions(candidate, extensions);
                SqliteCompat.RegisterCompatFunctions(candidate);
                conn = candidate;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                try { candidate.Dispose(); } catch { }
            }
        }
        if (conn is null)
        {
            if (encrypted) throw new InvalidOperationException("Encrypted SQLite database unlock failed. Check the password/key and cipher.", lastError);
            throw new InvalidOperationException("SQLite connection failed: " + (lastError?.Message ?? "unknown error"), lastError);
        }
        try
        {
            foreach (string attached in config.AttachedDatabases)
                AttachDatabase(conn, attached);
        }
        catch
        {
            try { conn.Dispose(); } catch { }
            throw;
        }
        string version = "SQLite";
        try
        {
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "select sqlite_version()";
            version = "SQLite " + Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        catch { }
        var session = new SqliteSession(config, conn, path, version);
        await session.ApplyInitialScriptAsync(config.InitScript, cancellationToken).ConfigureAwait(false);
        return session;
    }

    /// <summary>对应 dbx <c>validate_persistent_attachments</c>。</summary>
    public static void ValidatePersistentAttachments(string mainPath, string cipherKey, bool hasAttachments)
    {
        if (!hasAttachments) return;
        if (SqlitePaths.IsMemoryDatabasePath(mainPath))
            throw new InvalidOperationException("Persistent SQLite attachments are unavailable for an in-memory main database because reconnecting would discard its data.");
        if (!string.IsNullOrEmpty(cipherKey))
            throw new InvalidOperationException("Persistent SQLite attachments are unavailable for encrypted connections because each attached database requires an explicit key.");
    }

    private static string BuildConnectionString(string path, bool isMemory, bool createIfMissing, string uriQuery)
    {
        var sb = new StringBuilder();
        string dataSource = path;
        string? mode = null;
        bool immutable = false;
        if (uriQuery.Length > 0)
        {
            // Microsoft.Data.Sqlite 不解析 Data Source 中的 URI 查询串：把显式参数转成连接串关键字。
            dataSource = path.Split('?', '#')[0];
            foreach ((string key, string value) in ParseUriQuery(uriQuery))
            {
                switch (key)
                {
                    case "mode": mode = value; break;
                    case "cache":
                        if (value.Equals("shared", StringComparison.OrdinalIgnoreCase)) sb.Append("Cache=Shared;");
                        else if (value.Equals("private", StringComparison.OrdinalIgnoreCase)) sb.Append("Cache=Private;");
                        break;
                    case "immutable":
                        immutable = IsTruthy(value);
                        break;
                    case "nolock":
                    case "vfs":
                    case "psow":
                        break;
                }
            }
        }
        if (immutable || (mode is not null && mode.Equals("ro", StringComparison.OrdinalIgnoreCase)))
            mode = "ro";
        string sqliteMode = mode switch
        {
            "ro" => "ReadOnly",
            "rw" => "ReadWrite",
            "rwc" => "ReadWriteCreate",
            "memory" => "Memory",
            _ => "",
        };
        if (sqliteMode.Length == 0)
            sqliteMode = isMemory ? "Memory" : createIfMissing ? "ReadWriteCreate" : "ReadWrite";
        sb.Append("Data Source=").Append(dataSource).Append(';');
        sb.Append("Mode=").Append(sqliteMode).Append(';');
        if (!sb.ToString().Contains("Cache=", StringComparison.Ordinal))
            sb.Append("Cache=").Append(isMemory ? "Shared" : "Private").Append(';');
        sb.Append("Pooling=False;");
        return sb.ToString();
    }

    /// <summary>对应 dbx <c>decode_url_param</c>（宽松百分号解码）。</summary>
    public static string DecodeUrlParam(string value) => SqlitePaths.DecodeUrlParam(value);

    private static IEnumerable<(string Key, string Value)> ParseUriQuery(string query)
    {
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string key = SqlitePaths.AsciiLower((eq < 0 ? part : part[..eq]).Trim());
            string value = eq < 0 ? "" : SqlitePaths.DecodeUrlParam(part[(eq + 1)..]);
            if (key.Length > 0) yield return (key, value);
        }
    }

    private static bool IsTruthy(string value) =>
        value.Equals("1", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase)
        || value.Equals("yes", StringComparison.OrdinalIgnoreCase) || value.Equals("on", StringComparison.OrdinalIgnoreCase);

    /// <summary>对应 dbx <c>attach_database</c>：校验名称后 ATTACH 附加库（支持 <c>name|path</c> / <c>name=path</c> 写法）。</summary>
    public static void AttachDatabase(SqliteConnection conn, string attached)
    {
        string name;
        string path;
        int bar = attached.IndexOf('|');
        if (bar >= 0)
        {
            name = attached[..bar];
            path = attached[(bar + 1)..];
        }
        else
        {
            int eq = attached.IndexOf('=');
            if (eq > 0)
            {
                name = attached[..eq];
                path = attached[(eq + 1)..];
            }
            else
            {
                name = Path.GetFileNameWithoutExtension(attached);
                path = attached;
            }
        }
        name = name.Trim();
        path = SqlitePaths.ExpandTilde(path.Trim());
        if (name.Length == 0) throw new InvalidOperationException("SQLite attached database name cannot be empty");
        if (name.Equals("main", StringComparison.OrdinalIgnoreCase) || name.Equals("temp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"SQLite database name \"{name}\" is reserved");
        if (!SqlitePaths.IsMemoryDatabasePath(path))
            SqlitePaths.ValidateFilePath(path, SqlitePaths.IsNetworkPath);
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"ATTACH DATABASE ?1 AS {SqliteSession.QuoteIdent(name)}";
        cmd.Parameters.AddWithValue("?1", path);
        try
        {
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to attach SQLite database \"{name}\": {ex.Message}", ex);
        }
    }
}

/// <summary>
/// SQLite 会话：基于 Microsoft.Data.Sqlite 同步 API 的异步包装。
/// 行为对应 dbx <c>sqlite.rs</c> 的 execute_query / list_tables / get_columns / list_indexes /
/// list_foreign_keys / list_triggers 等实现。
/// </summary>
public sealed class SqliteSession : IDatabaseSession
{
    private const int DefaultRowLimit = 10000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly SqliteConnection _conn;
    private readonly string _path;
    private readonly object _gate = new();
    private bool _disposed;

    public string ConnectionId { get; }
    public string ServerVersion { get; }
    public bool IsConnected => !_disposed && _conn.State == System.Data.ConnectionState.Open;
    public string CurrentDatabase => "main";

    public SqliteSession(ConnectionConfig config, SqliteConnection conn, string path, string version)
    {
        ConnectionId = config.Id;
        _conn = conn;
        _path = path;
        ServerVersion = version;
        try
        {
            using SqliteCommand pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }
        catch { }
    }

    /// <summary>对应 dbx 连接配置的 <c>init_script</c>：连接成功后执行初始化脚本。</summary>
    internal async Task ApplyInitialScriptAsync(string? initSql, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(initSql)) return;
        await ExecuteMultiAsync(initSql, null, cancellationToken).ConfigureAwait(false);
    }

    public Task UseDatabaseAsync(string database, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<QueryResult> ExecuteQueryAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ExecuteQueryCore(sql, options, cancellationToken, Array.Empty<(string, object?)>()), cancellationToken);
    }

    public Task<List<SqlStatementResult>> ExecuteMultiAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var results = new List<SqlStatementResult>();
            foreach (string stmt in SqlScriptSplitter.Split(sql))
            {
                if (string.IsNullOrWhiteSpace(stmt)) continue;
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    QueryResult r = ExecuteQueryCore(stmt, options, cancellationToken, Array.Empty<(string, object?)>());
                    results.Add(new SqlStatementResult { Statement = stmt, Result = r, Success = true });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    results.Add(new SqlStatementResult { Statement = stmt, Error = ex.Message, Success = false });
                }
            }
            return results;
        }, cancellationToken);
    }

    public QueryResult ExecuteQueryCore(string sql, QueryExecutionOptions? options, params (string name, object? value)[] parameters) =>
        ExecuteQueryCore(sql, options, CancellationToken.None, parameters);

    private QueryResult ExecuteQueryCore(string sql, QueryExecutionOptions? options, CancellationToken cancellationToken, (string name, object? value)[] parameters)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            bool query = SqliteCompat.StatementReturnsRows(sql);
            if (options is { ReadOnly: true } && !query)
                throw new InvalidOperationException("当前会话为只读模式，仅允许执行查询语句。");
            var sw = Stopwatch.StartNew();
            var result = new QueryResult { Statement = sql };
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = SqliteCompat.NormalizeSqliteSql(sql);
            if (options?.TimeoutSecs > 0) cmd.CommandTimeout = options.TimeoutSecs;
            foreach (var (name, value) in parameters)
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            // 在底层连接上登记取消回调：即使 sqlite3_step 正在长时间阻塞（递归 CTE、全表排序等），
            // 取消令牌触发时也能通过 sqlite3_interrupt 立即中止语句。
            CancellationTokenRegistration cancelRegistration = default;
            if (cancellationToken.CanBeCanceled)
            {
                SqliteConnection conn = _conn;
                cancelRegistration = cancellationToken.Register(static state =>
                {
                    try { SqliteInterrupt.Interrupt((SqliteConnection)state!); } catch { }
                }, conn);
                cancellationToken.ThrowIfCancellationRequested();
            }
            try
            {
                return RunCoreLocked(cmd, query, options, result, sw, cancellationToken);
            }
            catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("查询已取消。", ex, cancellationToken);
            }
            finally
            {
                cancelRegistration.Dispose();
            }
        }
    }

    private static QueryResult RunCoreLocked(SqliteCommand cmd, bool query, QueryExecutionOptions? options, QueryResult result, Stopwatch sw, CancellationToken cancellationToken)
    {
        if (!query)
        {
            result.AffectedRows = cmd.ExecuteNonQuery();
            result.ExecutionTimeMs = sw.Elapsed.TotalMilliseconds;
            return result;
        }
        int rowLimit = options is { MaxRows: > 0 } ? (int)Math.Max(1L, Math.Min(options.MaxRows, int.MaxValue)) : DefaultRowLimit;
        using var reader = cmd.ExecuteReader();
        do
        {
            int startColumns = result.Columns.Count;
            var declTypes = new List<string>();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                result.Columns.Add(reader.GetName(i));
                string declared = "";
                try { declared = reader.GetDataTypeName(i) ?? ""; } catch { }
                declTypes.Add(declared);
                string typeName = declared.Length > 0 ? declared.ToUpperInvariant() : "TEXT";
                result.ColumnTypes.Add(MapTypeName(typeName));
                result.ColumnSortables.Add(true);
            }
            while (true)
            {
                // 行读取循环内检查取消：长查询/大结果集在取消令牌触发后尽快中止。
                cancellationToken.ThrowIfCancellationRequested();
                if (!reader.Read()) break;
                int count = reader.FieldCount;
                var row = new List<string?>(startColumns + count);
                var raw = new List<object?>(startColumns + count);
                for (int i = 0; i < startColumns; i++) { row.Add(null); raw.Add(null); }
                for (int i = 0; i < count; i++)
                {
                    if (reader.IsDBNull(i))
                    {
                        row.Add(null);
                        raw.Add(null);
                        continue;
                    }
                    object v = reader.GetValue(i);
                    raw.Add(v);
                    row.Add(ConvertValue(v, result.ColumnTypes[startColumns + i], declTypes[i]));
                }
                result.Rows.Add(row);
                result.RawRows.Add(raw);
                if (result.Rows.Count > rowLimit)
                {
                    // 多读一行以判定是否截断（对应 dbx 取 limit+1 行的做法），最终只保留 limit 行。
                    result.Rows.RemoveAt(rowLimit);
                    result.RawRows.RemoveAt(rowLimit);
                    result.Truncated = true;
                    break;
                }
            }
            if (result.Truncated) break;
        } while (reader.NextResult());
        result.ExecutionTimeMs = sw.Elapsed.TotalMilliseconds;
        return result;
    }

    private static readonly char[] LowerHexDigits = "0123456789abcdef".ToCharArray();

    /// <summary>小写十六进制编码（不依赖 ToLowerInvariant 的全球化数据，NativeAOT 友好）。</summary>
    internal static string HexLower(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return "";
        var chars = new char[bytes.Length * 2];
        for (int i = 0; i < bytes.Length; i++)
        {
            chars[i * 2] = LowerHexDigits[bytes[i] >> 4];
            chars[i * 2 + 1] = LowerHexDigits[bytes[i] & 0xF];
        }
        return new string(chars);
    }

    internal static string MapTypeName(string nativeType) => nativeType switch
    {
        "INTEGER" or "INT" or "BIGINT" or "SMALLINT" or "TINYINT" or "INT2" or "INT8" => "INTEGER",
        "REAL" or "DOUBLE" or "FLOAT" or "NUMERIC" or "DECIMAL" => "REAL",
        "BLOB" => "BLOB",
        "TEXT" or "VARCHAR" or "CHAR" or "CLOB" or "NVARCHAR" => "TEXT",
        _ => nativeType.Length > 0 ? nativeType : "TEXT",
    };

    /// <summary>
    /// 对应 dbx <c>sqlite_value_ref_to_json</c>：BLOB 列（TEXT 亲和性且内容为合法 UTF-8）显示为文本，
    /// 其余二进制值显示为小写 <c>0x</c> 十六进制。
    /// </summary>
    internal static string? ConvertValue(object? value, string mappedType, string? declaredType)
    {
        switch (value)
        {
            case null:
            case DBNull:
                return null;
            case byte[] bytes:
                if (SqliteCompat.IsSqliteTextAffinity(declaredType))
                {
                    try { return StrictUtf8.GetString(bytes); }
                    catch (DecoderFallbackException) { }
                }
                return "0x" + HexLower(bytes);
            case double d:
                // 对应 reference：Real 值非有限时序列化为 JSON null；有限值按最短可往返形式输出。
                return double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : null;
            case float f:
                return float.IsFinite(f) ? f.ToString("R", CultureInfo.InvariantCulture) : null;
            case IFormattable formattable:
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            default:
                return value.ToString();
        }
    }

    // ───────────────────────── schema 名称解析（对应 dbx schema_name / is_sqlite_file_namespace） ─────────────────────────

    internal static string SqliteSchemaName(string? value)
    {
        string trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0 || IsSqliteFileNamespace(trimmed)) return "main";
        return trimmed;
    }

    private static bool IsSqliteFileNamespace(string value)
    {
        string lower = SqlitePaths.AsciiLower(value);
        int cut = lower.IndexOfAny(['?', '#']);
        string path = cut >= 0 ? lower[..cut] : lower;
        if (lower == ":memory:" || lower.StartsWith("file:", StringComparison.Ordinal) || lower.StartsWith("sqlite:", StringComparison.Ordinal)) return true;
        if (value.StartsWith('/') || value.StartsWith('\\') || value.StartsWith("~/", StringComparison.Ordinal)
            || value.StartsWith("./", StringComparison.Ordinal) || value.StartsWith("../", StringComparison.Ordinal)) return true;
        if (value.Contains('/') || value.Contains('\\')) return true;
        if (path.EndsWith(".db", StringComparison.Ordinal) || path.EndsWith(".db3", StringComparison.Ordinal)
            || path.EndsWith(".sqlite", StringComparison.Ordinal) || path.EndsWith(".sqlite3", StringComparison.Ordinal)) return true;
        if (value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && (value[2] == '/' || value[2] == '\\')) return true;
        return false;
    }

    internal string SqliteSchemaNameForConnection(SqliteConnection conn, string? value)
    {
        string trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0) return "main";
        try
        {
            using SqliteCommand cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA database_list";
            using SqliteDataReader reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(1)) continue;
                if (reader.GetString(1).Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                    return trimmed;
            }
        }
        catch { }
        return SqliteSchemaName(trimmed);
    }

    private static string SqliteQuoteString(string value) => "'" + value.Replace("'", "''") + "'";

    private string SchemaName(string? schema) => SqliteSchemaNameForConnection(_conn, schema);

    private string ResolveTableRef(string? schema, string table) =>
        QuoteIdent(SchemaName(schema)) + "." + QuoteIdent(table);

    // ───────────────────────── 元数据 ─────────────────────────

    public Task<List<DatabaseInfo>> ListDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<DatabaseInfo> { new() { Name = "main", Comment = _path } };
        try
        {
            QueryResult r = ExecuteQueryCore("PRAGMA database_list", null);
            foreach (List<string?> row in r.Rows)
            {
                if (row.Count < 2 || string.IsNullOrEmpty(row[1])) continue;
                if (row[1]!.Equals("temp", StringComparison.OrdinalIgnoreCase)) continue;
                if (list.Any(d => d.Name.Equals(row[1], StringComparison.OrdinalIgnoreCase))) continue;
                list.Add(new DatabaseInfo { Name = row[1]!, Comment = row.Count > 2 ? row[2] : null });
            }
        }
        catch { }
        return Task.FromResult(list);
    }

    public Task<List<SchemaInfo>> ListSchemasAsync(string? database, CancellationToken cancellationToken = default) =>
        Task.FromResult(new List<SchemaInfo> { new() { Name = "main" } });

    public Task<List<TableInfo>> ListTablesAsync(string? database, string? schema, CancellationToken cancellationToken = default)
    {
        var list = new List<TableInfo>();
        string s = SchemaName(schema);
        // 对应 dbx list_tables：只取 name/type，视图映射为 VIEW，其余映射为 BASE TABLE。
        QueryResult r = ExecuteQueryCore(
            $"SELECT name, type FROM {QuoteIdent(s)}.sqlite_master WHERE type IN ('table','view') AND name NOT LIKE 'sqlite_%' ORDER BY name", null);
        foreach (List<string?> row in r.Rows)
        {
            if (row.Count < 2 || row[0] is null) continue;
            string kind = row[1] ?? "table";
            list.Add(new TableInfo { Name = row[0]!, Database = s, Schema = s, Type = kind == "view" ? "VIEW" : "BASE TABLE", Comment = null });
        }
        return Task.FromResult(list);
    }

    public Task<List<TreeItem>> ListTableObjectsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        var list = new List<TreeItem>();
        string s = SchemaName(schema);
        CatchTableProbe(() =>
        {
            QueryResult cols = ExecuteQueryCore($"PRAGMA {QuoteIdent(s)}.table_info({SqliteQuoteString(table)})", null);
            foreach (List<string?> row in cols.Rows)
            {
                if (row.Count < 6 || row[1] is null) continue;
                bool pk = int.TryParse(row[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pkPos) && pkPos > 0;
                list.Add(new TreeItem { Id = $"col:{table}:{row[1]}", Label = row[1]!, Kind = TreeNodeKind.Column, ObjectName = table, Meta = new() { ["type"] = row[2] ?? "", ["nullable"] = row[3] == "0" ? "0" : "1", ["pk"] = pk ? "1" : "0", ["default"] = row[4] ?? "" } });
            }
            QueryResult idx = ExecuteQueryCore($"PRAGMA {QuoteIdent(s)}.index_list({SqliteQuoteString(table)})", null);
            foreach (List<string?> row in idx.Rows)
            {
                if (row.Count < 3 || row[1] is null) continue;
                list.Add(new TreeItem { Id = $"idx:{table}:{row[1]}", Label = row[1]!, Kind = TreeNodeKind.Index, ObjectName = table, Meta = new() { ["unique"] = row[2] == "1" ? "1" : "0" } });
            }
            QueryResult trgs = ExecuteQueryCore(
                $"SELECT name, sql FROM {QuoteIdent(s)}.sqlite_master WHERE type = 'trigger' AND tbl_name = $t ORDER BY name", null, ("$t", table));
            foreach (List<string?> row in trgs.Rows)
            {
                if (row.Count < 2 || row[0] is null) continue;
                string sqlText = row[1] ?? "";
                // 对应 dbx list_triggers：在整段 SQL 大写文本中按 BEFORE→AFTER→INSTEAD OF、INSERT→UPDATE→DELETE 判定。
                string upper = SqlitePaths.AsciiUpper(sqlText);
                string timing = upper.Contains("BEFORE", StringComparison.Ordinal) ? "BEFORE"
                    : upper.Contains("AFTER", StringComparison.Ordinal) ? "AFTER"
                    : "INSTEAD OF";
                string evt = upper.Contains("INSERT", StringComparison.Ordinal) ? "INSERT"
                    : upper.Contains("UPDATE", StringComparison.Ordinal) ? "UPDATE"
                    : "DELETE";
                list.Add(new TreeItem
                {
                    Id = $"trg:{table}:{row[0]}",
                    Label = row[0]!,
                    Kind = TreeNodeKind.Trigger,
                    ObjectName = table,
                    Meta = new() { ["event"] = evt, ["timing"] = timing, ["statement"] = sqlText },
                });
            }
        });
        return Task.FromResult(list);
    }

    private static void CatchTableProbe(Action a)
    {
        try { a(); } catch { }
    }

    /// <summary>
    /// 从 CREATE TRIGGER 头部提取触发时机与事件（跳过注释/引号内的 CREATE TRIGGER [IF NOT EXISTS] [schema.]name）。
    /// 仅供测试校验 / 辅助；<see cref="ListTableObjectsAsync"/> 本身与 dbx 一致按整段 SQL 文本判定。
    /// </summary>
    internal static (string Timing, string Event) ParseSqliteTriggerHeader(string sql)
    {
        var tokens = new List<string>();
        int i = 0;
        int len = sql.Length;
        while (i < len && tokens.Count < 16)
        {
            char c = sql[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && i + 1 < len && sql[i + 1] == '-')
            {
                while (i < len && sql[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < len && sql[i + 1] == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? len : end + 2;
                continue;
            }
            if (c is '\'' or '"' or '`')
            {
                i++;
                while (i < len)
                {
                    if (sql[i] == c)
                    {
                        i++;
                        if (i < len && sql[i] == c) { i++; continue; }
                        break;
                    }
                    i++;
                }
                tokens.Add("\"\"");
                continue;
            }
            if (c == '[')
            {
                int end = sql.IndexOf(']', i + 1);
                i = end < 0 ? len : end + 1;
                tokens.Add("\"\"");
                continue;
            }
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = i;
                while (i < len && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                tokens.Add(sql[start..i].ToUpperInvariant());
                continue;
            }
            tokens.Add(c.ToString());
            i++;
        }
        int create = tokens.IndexOf("CREATE");
        string timing = "AFTER";
        string evt = "DELETE";
        for (int k = create + 1; k < tokens.Count; k++)
        {
            string t = tokens[k];
            if (t is "BEFORE" or "AFTER" or "INSTEAD") { timing = t; continue; }
            if (t is "INSERT" or "UPDATE" or "DELETE") { evt = t; break; }
        }
        if (timing == "INSTEAD") timing = "INSTEAD OF";
        return (timing, evt);
    }

    public Task<TableSchemaInfo> GetTableSchemaAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        string s = SchemaName(schema);
        var info = new TableSchemaInfo { Table = new TableInfo { Name = table, Database = s, Schema = s, Type = "table" } };
        QueryResult ddl = ExecuteQueryCore($"SELECT sql FROM {QuoteIdent(s)}.sqlite_master WHERE name = $t", null, ("$t", table));
        string? createSql = ddl.Rows.Count > 0 ? ddl.Rows[0][0] : null;
        if (createSql != null) info = info with { CreateSql = createSql };
        HashSet<string> autoincColumns = SqliteAutoincrementParser.Parse(createSql);

        QueryResult cols = ExecuteQueryCore($"PRAGMA {QuoteIdent(s)}.table_info({SqliteQuoteString(table)})", null);
        foreach (List<string?> row in cols.Rows)
        {
            if (row.Count < 6 || row[1] is null) continue;
            string name = row[1]!;
            string type = row[2] ?? "";
            bool notNull = row[3] == "1";
            bool pk = int.TryParse(row[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pkPos) && pkPos > 0;
            // 对应 dbx get_columns：type 保持 table_info 的原始声明；精度/长度等元数据不填充。
            info.Columns.Add(new ColumnInfo
            {
                Name = name,
                Type = type,
                Nullable = !notNull,
                DefaultValue = string.IsNullOrEmpty(row[4]) ? null : row[4],
                IsPrimaryKey = pk,
                IsAutoIncrement = pk && autoincColumns.Contains(SqlitePaths.AsciiLower(name)),
                Comment = null,
                OrdinalPosition = info.Columns.Count + 1,
            });
        }
        QueryResult idx = ExecuteQueryCore($"PRAGMA {QuoteIdent(s)}.index_list({SqliteQuoteString(table)})", null);
        foreach (List<string?> row in idx.Rows)
        {
            if (row.Count < 4 || row[1] is null) continue;
            string indexName = row[1]!;
            QueryResult idxInfo = ExecuteQueryCore($"PRAGMA {QuoteIdent(s)}.index_info({SqliteQuoteString(indexName)})", null);
            var idxCols = new List<string>();
            foreach (List<string?> c in idxInfo.Rows)
                if (c.Count > 2 && c[2] is not null) idxCols.Add(c[2]!);
            // 对应 dbx list_indexes：不加类型与注释；IsPrimary 由 origin == "pk" 判定。
            info.Indexes.Add(new IndexInfo
            {
                Name = indexName,
                Columns = idxCols,
                IsUnique = row[2] == "1",
                IsPrimary = row[3] == "pk",
                Type = null,
                Comment = null,
            });
        }
        QueryResult fks = ExecuteQueryCore($"PRAGMA {QuoteIdent(s)}.foreign_key_list({SqliteQuoteString(table)})", null);
        foreach (List<string?> row in fks.Rows)
        {
            if (row.Count < 5 || row[0] is null) continue;
            info.ForeignKeys.Add(new ForeignKeyInfo
            {
                Name = "fk_" + row[0]!,
                Columns = [row[3] ?? ""],
                ReferencedTable = row[2] ?? "",
                ReferencedColumns = [row[4] ?? ""],
                OnUpdate = null,
                OnDelete = null,
            });
        }
        return Task.FromResult(info);
    }

    internal static (int? len, int? prec, int? scale) ParseTypeLength(string type)
    {
        int lp = type.IndexOf('(');
        if (lp < 0) return (null, null, null);
        int rp = type.IndexOf(')', lp + 1);
        if (rp < 0) return (null, null, null);
        string inner = type[(lp + 1)..rp];
        string[] parts = inner.Split(',');
        if (!int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int a) || a < 0) return (null, null, null);
        if (parts.Length > 1 && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int b) && b >= 0) return (null, a, b);
        return (a, null, null);
    }

    internal static string NormalizeDeclaredType(string type)
    {
        string t = type.Trim();
        int lp = t.IndexOf('(');
        return (lp > 0 ? t[..lp] : t).ToUpperInvariant();
    }

    public Task<List<ColumnInfo>> GetColumnsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default) =>
        GetTableSchemaAsync(database, schema, table, cancellationToken).ContinueWith(t => t.Result.Columns, cancellationToken, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    // ───────────────────────── 数据读写 ─────────────────────────

    public Task<QueryResult> GetTableDataAsync(string? database, string? schema, string table, int limit, int offset, string? orderBy, string? where, CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();
        sb.Append("SELECT * FROM ").Append(ResolveTableRef(schema, table));
        if (!string.IsNullOrWhiteSpace(where)) sb.Append(" WHERE ").Append(where);
        if (!string.IsNullOrWhiteSpace(orderBy)) sb.Append(" ORDER BY ").Append(orderBy);
        sb.Append(" LIMIT ").Append(limit).Append(" OFFSET ").Append(offset).Append(';');
        return Task.Run(() => ExecuteQueryCore(sb.ToString(), new QueryExecutionOptions { PageSize = limit }, cancellationToken, Array.Empty<(string, object?)>()), cancellationToken);
    }

    public Task<long> CountTableRowsAsync(string? database, string? schema, string table, string? where, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            string sql = $"SELECT COUNT(*) FROM {ResolveTableRef(schema, table)}" + (string.IsNullOrWhiteSpace(where) ? "" : " WHERE " + where);
            QueryResult r = ExecuteQueryCore(sql, null, cancellationToken, Array.Empty<(string, object?)>());
            return long.TryParse(r.Rows.FirstOrDefault()?.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long c) ? c : 0;
        }, cancellationToken);
    }

    public Task<long> UpdateCellAsync(string? database, string? schema, string table, string column, string? newValue, IReadOnlyDictionary<string, string?> keyColumns, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var sql = new StringBuilder("UPDATE ").Append(ResolveTableRef(schema, table)).Append(" SET ").Append(QuoteIdent(column)).Append(" = $nv");
            var parameters = new List<(string, object?)> { ("$nv", newValue) };
            AppendWhere(sql, keyColumns, parameters, out int count);
            if (count == 0) throw new InvalidOperationException("无法定位要更新的行（缺少主键或唯一键）。");
            QueryResult r = ExecuteQueryCore(sql.ToString(), null, parameters.ToArray());
            return r.AffectedRows;
        }, cancellationToken);
    }

    public Task<long> InsertRowAsync(string? database, string? schema, string table, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            string tableRef = ResolveTableRef(schema, table);
            if (values.Count == 0)
            {
                QueryResult r0 = ExecuteQueryCore($"INSERT INTO {tableRef} DEFAULT VALUES", null);
                return r0.AffectedRows;
            }
            var cols = new StringBuilder();
            var vals = new StringBuilder();
            var parameters = new List<(string, object?)>();
            int i = 0;
            foreach (var kv in values)
            {
                if (i > 0) { cols.Append(", "); vals.Append(", "); }
                cols.Append(QuoteIdent(kv.Key));
                string p = "$p" + i;
                vals.Append(p);
                parameters.Add((p, kv.Value));
                i++;
            }
            QueryResult r = ExecuteQueryCore($"INSERT INTO {tableRef} ({cols}) VALUES ({vals})", null, parameters.ToArray());
            return r.AffectedRows;
        }, cancellationToken);
    }

    public Task<long> DeleteRowsAsync(string? database, string? schema, string table, IReadOnlyList<IReadOnlyDictionary<string, string?>> keys, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            long total = 0;
            string tableRef = ResolveTableRef(schema, table);
            foreach (IReadOnlyDictionary<string, string?> key in keys)
            {
                var sql = new StringBuilder("DELETE FROM ").Append(tableRef);
                var parameters = new List<(string, object?)>();
                AppendWhere(sql, key, parameters, out int count);
                if (count == 0) continue;
                total += ExecuteQueryCore(sql.ToString(), null, parameters.ToArray()).AffectedRows;
            }
            return total;
        }, cancellationToken);
    }

    private static void AppendWhere(StringBuilder sql, IReadOnlyDictionary<string, string?> keyColumns, List<(string, object?)> parameters, out int count)
    {
        count = 0;
        foreach (var kv in keyColumns)
        {
            if (count == 0) sql.Append(" WHERE ");
            else sql.Append(" AND ");
            string p = "$w" + count;
            if (kv.Value is null) sql.Append(QuoteIdent(kv.Key)).Append(" IS NULL");
            else { sql.Append(QuoteIdent(kv.Key)).Append(" = ").Append(p); parameters.Add((p, kv.Value)); }
            count++;
        }
    }

    // ───────────────────────── 源码 / 执行计划 ─────────────────────────

    public Task ExecuteDdlAsync(string sql, CancellationToken cancellationToken = default) =>
        Task.Run(() => ExecuteQueryCore(sql, null, cancellationToken, Array.Empty<(string, object?)>()), cancellationToken).ContinueWith(_ => { }, cancellationToken, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    /// <summary>把界面传入的对象类型映射为 sqlite_master.type（table 支撑 DDL 查看，routine 对应函数/存储过程等无独立类型）。</summary>
    private static string SqliteObjectType(string kind)
    {
        string lower = SqlitePaths.AsciiLower((kind ?? "").Trim());
        return lower switch
        {
            "view" or "materializedview" => "view",
            "trigger" => "trigger",
            "table" => "table",
            "procedure" or "function" or "event" or "sequence" or "synonym" or "job"
                or "package" or "packagebody" or "type" or "typebody" => "routine",
            _ => lower,
        };
    }

    public Task<string?> GetObjectSourceAsync(string? database, string? schema, string name, string kind, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            string s = SchemaName(schema);
            QueryResult r = ExecuteQueryCore(
                $"SELECT sql FROM {QuoteIdent(s)}.sqlite_master WHERE type = $k AND name = $n", null,
                ("$k", SqliteObjectType(kind)), ("$n", name));
            return r.Rows.Count > 0 ? r.Rows[0][0] : null;
        }, cancellationToken);
    }

    public Task<QueryResult> ExplainAsync(string sql, CancellationToken cancellationToken = default) =>
        Task.Run(() => ExecuteQueryCore("EXPLAIN QUERY PLAN " + sql, null, cancellationToken, Array.Empty<(string, object?)>()), cancellationToken);

    public Task<QueryResult?> FetchMoreAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<QueryResult?>(null);

    public Task CloseQuerySessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _conn.Dispose();
        return ValueTask.CompletedTask;
    }

    internal static string QuoteIdent(string ident) => "\"" + ident.Replace("\"", "\"\"") + "\"";
}

/// <summary>SQL 脚本切分器：按语句边界切分（处理引号、注释、$$ 美元引号、触发器 BEGIN...END）。</summary>
public static class SqlScriptSplitter
{
    public static List<string> Split(string sql)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(sql)) return result;
        var sb = new StringBuilder();
        int i = 0;
        int n = sql.Length;
        char quote = '\0';
        string dollarTag = "";
        int beginDepth = 0;
        int caseDepth = 0;
        string lastWord = "";
        while (i < n)
        {
            char c = sql[i];
            if (char.IsLetter(c) || c == '_')
            {
                int w = i;
                while (i < n && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                string word = sql[w..i];
                sb.Append(word);
                if (word.Equals("case", StringComparison.OrdinalIgnoreCase)) caseDepth++;
                else if (word.Equals("end", StringComparison.OrdinalIgnoreCase) && caseDepth > 0) caseDepth--;
                else if (word.Equals("begin", StringComparison.OrdinalIgnoreCase)) beginDepth++;
                else if (word.Equals("end", StringComparison.OrdinalIgnoreCase) && beginDepth > 0) beginDepth--;
                lastWord = word;
                continue;
            }
            if (quote != '\0')
            {
                sb.Append(c);
                if (c == quote)
                {
                    if (i + 1 < n && sql[i + 1] == quote) { sb.Append(sql[i + 1]); i += 2; continue; }
                    quote = '\0';
                }
                else if (c == '\\' && quote == '\'' && i + 1 < n) { sb.Append(sql[i + 1]); i += 2; continue; }
                i++;
                continue;
            }
            if (dollarTag.Length > 0)
            {
                if (sql.AsSpan(i).StartsWith(dollarTag, StringComparison.Ordinal))
                {
                    sb.Append(dollarTag);
                    i += dollarTag.Length;
                    dollarTag = "";
                    continue;
                }
                sb.Append(c);
                i++;
                continue;
            }
            if (c == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                int nl = sql.IndexOf('\n', i);
                if (nl < 0) { sb.Append(sql.AsSpan(i)); break; }
                sb.Append(sql.AsSpan(i, nl - i + 1));
                i = nl + 1;
                continue;
            }
            if (c == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) { sb.Append(sql.AsSpan(i)); break; }
                sb.Append(sql.AsSpan(i, end - i + 2));
                i = end + 2;
                continue;
            }
            if (c is '\'' or '"' or '`')
            {
                quote = c;
                sb.Append(c);
                i++;
                continue;
            }
            if (c == '$')
            {
                int j = i + 1;
                while (j < n && (char.IsLetterOrDigit(sql[j]) || sql[j] == '_')) j++;
                if (j < n && sql[j] == '$')
                {
                    dollarTag = sql[i..(j + 1)];
                    sb.Append(dollarTag);
                    i = j + 1;
                    continue;
                }
            }
            if (c == ';' && beginDepth == 0 && caseDepth == 0)
            {
                string stmt = sb.ToString().Trim();
                if (stmt.Length > 0) result.Add(stmt);
                sb.Clear();
                i++;
                continue;
            }
            sb.Append(c);
            i++;
        }
        string last = sb.ToString().Trim();
        if (last.Length > 0) result.Add(last);
        return result;
    }
}

/// <summary>
/// 通过原生 SQLite 句柄（<c>sqlite3_interrupt</c>）中断正在执行的语句：
/// Microsoft.Data.Sqlite 未公开 Interrupt，这里动态解析原生库中的中断入口并调用当前连接的句柄。
/// </summary>
internal static class SqliteInterrupt
{
    private static readonly Lazy<InterruptDelegate?> InterruptFn = new(ResolveInterrupt, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Func<SqliteConnection, nint>? HandleAccessor = CreateHandleAccessor();

    private delegate void InterruptDelegate(nint db);

    public static void Interrupt(SqliteConnection connection)
    {
        InterruptDelegate? fn = InterruptFn.Value;
        if (fn is null || HandleAccessor is null) return;
        nint db = HandleAccessor(connection);
        if (db != 0) fn(db);
    }

    private static InterruptDelegate? ResolveInterrupt()
    {
        string[] candidates =
        {
            "e_sqlite3", "libe_sqlite3.so", "libe_sqlite3.dylib", "e_sqlite3.dll",
            "sqlite3", "libsqlite3.so", "libsqlite3.dylib", "winsqlite3.dll",
        };
        foreach (string name in candidates)
        {
            if (System.Runtime.InteropServices.NativeLibrary.TryLoad(name, typeof(SqliteInterrupt).Assembly, null, out nint lib)
                && System.Runtime.InteropServices.NativeLibrary.TryGetExport(lib, "sqlite3_interrupt", out nint fn))
            {
                return System.Runtime.InteropServices.Marshal.GetDelegateForFunctionPointer<InterruptDelegate>(fn);
            }
        }
        return null;
    }

    private static Func<SqliteConnection, nint>? CreateHandleAccessor()
    {
        try
        {
            // Microsoft.Data.Sqlite 11 公开了 SqliteConnection.Handle（SQLitePCL.sqlite3，SafeHandle）；旧版本退回私有字段 _handle。
            System.Reflection.PropertyInfo? property = typeof(SqliteConnection).GetProperty("Handle", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
            if (property is not null && typeof(System.Runtime.InteropServices.SafeHandle).IsAssignableFrom(property.PropertyType))
                return conn => property.GetValue(conn) is System.Runtime.InteropServices.SafeHandle handle ? handle.DangerousGetHandle() : 0;
            System.Reflection.FieldInfo? field = typeof(SqliteConnection).GetField("_handle", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (field is null) return null;
            return conn => field.GetValue(conn) is System.Runtime.InteropServices.SafeHandle handle ? handle.DangerousGetHandle() : 0;
        }
        catch
        {
            return null;
        }
    }
}
