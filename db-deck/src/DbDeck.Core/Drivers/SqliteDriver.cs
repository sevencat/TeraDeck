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
        path = SshTunnelPathExpand(path);
        if (path != ":memory:" && !path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            string full = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            path = full;
        }
        return new ConnectionEndpoint { FilePath = path };
    }

    private static string SshTunnelPathExpand(string path)
    {
        if (path.Length > 0 && path[0] == '~')
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return path.Length == 1 ? home : Path.Combine(home, path.TrimStart('~', '/', '\\'));
        }
        return path;
    }

    public Task<IDatabaseSession> ConnectAsync(ConnectionConfig config, ConnectionEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        string path = endpoint.FilePath ?? BuildEndpoint(config).FilePath!;
        string cs = BuildConnectionString(path);
        var conn = new SqliteConnection(cs);
        try
        {
            conn.Open();
        }
        catch
        {
            conn.Dispose();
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
        return Task.FromResult<IDatabaseSession>(new SqliteSession(config, conn, path, version));
    }

    private static string BuildConnectionString(string path)
    {
        // 默认只读否；启用外键，Foreign Keys=True 在连接建立后通过 PRAGMA 设置。
        var sb = new StringBuilder();
        sb.Append("Data Source=").Append(path).Append(';');
        sb.Append("Mode=").Append(path == ":memory:" ? "Memory" : "ReadWriteCreate").Append(';');
        sb.Append("Cache=Shared;");
        sb.Append("Pooling=False;");
        return sb.ToString();
    }
}

/// <summary>SQLite 会话：基于 Microsoft.Data.Sqlite 同步 API 的异步包装。</summary>
public sealed class SqliteSession : IDatabaseSession
{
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

    public Task UseDatabaseAsync(string database, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<QueryResult> ExecuteQueryAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ExecuteQueryCore(sql, options), cancellationToken);
    }

    public Task<List<SqlStatementResult>> ExecuteMultiAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var results = new List<SqlStatementResult>();
            foreach (string stmt in SqlScriptSplitter.Split(sql))
            {
                if (string.IsNullOrWhiteSpace(stmt)) continue;
                try
                {
                    QueryResult r = ExecuteQueryCore(stmt, options);
                    results.Add(new SqlStatementResult { Statement = stmt, Result = r, Success = true });
                }
                catch (Exception ex)
                {
                    results.Add(new SqlStatementResult { Statement = stmt, Error = ex.Message, Success = false });
                }
            }
            return results;
        }, cancellationToken);
    }

    public QueryResult ExecuteQueryCore(string sql, QueryExecutionOptions? options, params (string name, object? value)[] parameters)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var sw = Stopwatch.StartNew();
            var result = new QueryResult { Statement = sql };
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            if (options?.TimeoutSecs > 0) cmd.CommandTimeout = options.TimeoutSecs;
            foreach (var (name, value) in parameters)
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            bool query = IsQuery(sql);
            if (!query)
            {
                result.AffectedRows = cmd.ExecuteNonQuery();
                result.ExecutionTimeMs = sw.Elapsed.TotalMilliseconds;
                return result;
            }
            using var reader = cmd.ExecuteReader();
            do
            {
                int startColumns = result.Columns.Count;
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    result.Columns.Add(reader.GetName(i));
                    string typeName = "TEXT";
                    try { typeName = reader.GetDataTypeName(i).ToUpperInvariant(); } catch { }
                    if (string.IsNullOrEmpty(typeName)) typeName = "TEXT";
                    result.ColumnTypes.Add(MapTypeName(typeName));
                    result.ColumnSortables.Add(true);
                }
                long maxRows = options?.MaxRows ?? 0;
                while (reader.Read())
                {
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
                        row.Add(ConvertValue(v, result.ColumnTypes[startColumns + i]));
                    }
                    result.Rows.Add(row);
                    result.RawRows.Add(raw);
                    if (maxRows > 0 && result.Rows.Count >= maxRows)
                    {
                        result.Truncated = reader.Read();
                        break;
                    }
                }
            } while (reader.NextResult());
            result.ExecutionTimeMs = sw.Elapsed.TotalMilliseconds;
            return result;
        }
    }

    private static bool IsQuery(string sql)
    {
        string t = sql.TrimStart();
        return t.StartsWith("select", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("with", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("pragma", StringComparison.OrdinalIgnoreCase) && t.Contains('=') == false
            || t.StartsWith("explain", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("values", StringComparison.OrdinalIgnoreCase);
    }

    private static string TranslateSqliteError(SqliteException ex) => ex.Message;

    internal static string MapTypeName(string nativeType) => nativeType switch
    {
        "INTEGER" or "INT" or "BIGINT" or "SMALLINT" or "TINYINT" or "INT2" or "INT8" => "INTEGER",
        "REAL" or "DOUBLE" or "FLOAT" or "NUMERIC" or "DECIMAL" => "REAL",
        "BLOB" => "BLOB",
        "TEXT" or "VARCHAR" or "CHAR" or "CLOB" or "NVARCHAR" => "TEXT",
        _ => nativeType.Length > 0 ? nativeType : "TEXT",
    };

    private static string? ConvertValue(object value, string mappedType) => value switch
    {
        null => null,
        DBNull => null,
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    public Task<List<DatabaseInfo>> ListDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<DatabaseInfo> { new() { Name = "main", Comment = _path } };
        try
        {
            QueryResult r = ExecuteQueryCore("PRAGMA database_list", null);
            foreach (List<string?> row in r.Rows)
            {
                if (row.Count < 2 || string.IsNullOrEmpty(row[1])) continue;
                if (list.Any(d => d.Name == row[1])) continue;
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
        QueryResult r = ExecuteQueryCore(
            "SELECT name, type, sql FROM sqlite_master WHERE type IN ('table','view') AND name NOT LIKE 'sqlite_%' ORDER BY type, name", null);
        foreach (List<string?> row in r.Rows)
        {
            if (row.Count < 2 || row[0] is null) continue;
            list.Add(new TableInfo { Name = row[0]!, Database = "main", Schema = "main", Type = row[1] ?? "table", Comment = row.Count > 2 ? TruncateComment(row[2]) : null });
        }
        return Task.FromResult(list);
    }

    private static string? TruncateComment(string? sql) => string.IsNullOrEmpty(sql) ? null : (sql.Length > 400 ? sql[..400] + "…" : sql);

    public Task<List<TreeItem>> ListTableObjectsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        var list = new List<TreeItem>();
        CatchTableProbe(() =>
        {
            QueryResult cols = ExecuteQueryCore($"PRAGMA table_info({QuoteIdent(table)})", null);
            foreach (List<string?> row in cols.Rows)
            {
                if (row.Count < 6 || row[1] is null) continue;
                bool pk = row[5] == "1" || (int.TryParse(row[5], out int pkPos) && pkPos > 0);
                list.Add(new TreeItem { Id = $"col:{table}:{row[1]}", Label = row[1]!, Kind = TreeNodeKind.Column, ObjectName = table, Meta = new() { ["type"] = row[2] ?? "", ["nullable"] = row[3] == "0" ? "0" : "1", ["pk"] = pk ? "1" : "0", ["default"] = row[4] ?? "" } });
            }
            QueryResult idx = ExecuteQueryCore($"PRAGMA index_list({QuoteIdent(table)})", null);
            foreach (List<string?> row in idx.Rows)
            {
                if (row.Count < 3 || row[1] is null) continue;
                list.Add(new TreeItem { Id = $"idx:{table}:{row[1]}", Label = row[1]!, Kind = TreeNodeKind.Index, ObjectName = table, Meta = new() { ["unique"] = row[2] == "1" ? "1" : "0" } });
            }
        });
        return Task.FromResult(list);
    }

    private static void CatchTableProbe(Action a)
    {
        try { a(); } catch { }
    }

    public Task<TableSchemaInfo> GetTableSchemaAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        var info = new TableSchemaInfo { Table = new TableInfo { Name = table, Database = "main", Schema = "main", Type = "table" } };
        QueryResult ddl = ExecuteQueryCore("SELECT sql FROM sqlite_master WHERE name = $t", null, ("$t", table));
        if (ddl.Rows.Count > 0) info = info with { CreateSql = ddl.Rows[0][0] };

        QueryResult cols = ExecuteQueryCore($"PRAGMA table_xinfo({QuoteIdent(table)})", null);
        var columnNames = new List<string>();
        foreach (List<string?> row in cols.Rows)
        {
            if (row.Count < 6 || row[1] is null) continue;
            string type = row[2] ?? "";
            columnNames.Add(row[1]!);
            bool hidden = row.Count > 6 && row[6] != "0";
            if (hidden) continue;
            bool notNull = row[3] == "1";
            bool pk = row[5] != "0" && row[5] != null;
            (int? len, int? prec, int? scale) = ParseTypeLength(type);
            info.Columns.Add(new ColumnInfo
            {
                Name = row[1]!,
                Type = NormalizeDeclaredType(type),
                Nullable = !notNull && !pk,
                DefaultValue = string.IsNullOrEmpty(row[4]) ? null : row[4],
                IsPrimaryKey = pk,
                IsAutoIncrement = type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase) && pk,
                MaxLength = len,
                NumericPrecision = prec,
                NumericScale = scale,
                Comment = null,
                OrdinalPosition = info.Columns.Count + 1,
            });
        }
        QueryResult idx = ExecuteQueryCore($"PRAGMA index_list({QuoteIdent(table)})", null);
        foreach (List<string?> row in idx.Rows)
        {
            if (row.Count < 4 || row[1] is null) continue;
            QueryResult idxInfo = ExecuteQueryCore($"PRAGMA index_info({QuoteIdent(row[1]!)})", null);
            var idxCols = new List<string>();
            foreach (List<string?> c in idxInfo.Rows)
                if (c.Count > 2 && c[2] is not null) idxCols.Add(c[2]!);
            string indexName = row[1]!;
            bool autoIndex = indexName.StartsWith("sqlite_autoindex", StringComparison.OrdinalIgnoreCase);
            info.Indexes.Add(new IndexInfo { Name = indexName, Columns = idxCols, IsUnique = row[2] == "1", IsPrimary = autoIndex && row[3] == "1", Type = autoIndex ? "sqlite_autoindex" : "btree" });
        }
        QueryResult fks = ExecuteQueryCore($"PRAGMA foreign_key_list({QuoteIdent(table)})", null);
        var fkGroups = new Dictionary<int, ForeignKeyInfoBuilder>();
        foreach (List<string?> row in fks.Rows)
        {
            if (row.Count < 8 || row[0] is null) continue;
            int id = int.Parse(row[0]!, CultureInfo.InvariantCulture);
            if (!fkGroups.TryGetValue(id, out ForeignKeyInfoBuilder? b))
            {
                b = new ForeignKeyInfoBuilder { ReferencedTable = row[2] ?? "", OnUpdate = row[5] ?? "", OnDelete = row[6] ?? "" };
                fkGroups[id] = b;
            }
            b.Columns.Add(row[3] ?? "");
            b.ReferencedColumns.Add(row[4] ?? "");
        }
        foreach (var kv in fkGroups)
            info.ForeignKeys.Add(new ForeignKeyInfo { Name = $"fk_{table}_{kv.Key}", Columns = kv.Value.Columns, ReferencedTable = kv.Value.ReferencedTable, ReferencedColumns = kv.Value.ReferencedColumns, OnUpdate = kv.Value.OnUpdate, OnDelete = kv.Value.OnDelete });
        _ = columnNames;
        return Task.FromResult(info);
    }

    private sealed class ForeignKeyInfoBuilder
    {
        public List<string> Columns { get; } = new();
        public List<string> ReferencedColumns { get; } = new();
        public string ReferencedTable { get; set; } = "";
        public string? OnUpdate { get; set; }
        public string? OnDelete { get; set; }
    }

    internal static (int? len, int? prec, int? scale) ParseTypeLength(string type)
    {
        int lp = type.IndexOf('(');
        if (lp < 0) return (null, null, null);
        int rp = type.IndexOf(')', lp + 1);
        if (rp < 0) return (null, null, null);
        string inner = type[(lp + 1)..rp];
        string[] parts = inner.Split(',');
        if (!int.TryParse(parts[0].Trim(), out int a)) return (null, null, null);
        if (parts.Length > 1 && int.TryParse(parts[1].Trim(), out int b)) return (null, a, b);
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

    public Task<QueryResult> GetTableDataAsync(string? database, string? schema, string table, int limit, int offset, string? orderBy, string? where, CancellationToken cancellationToken = default)
    {
        var sb = new StringBuilder();
        sb.Append("SELECT * FROM ").Append(QuoteIdent(table));
        if (!string.IsNullOrWhiteSpace(where)) sb.Append(" WHERE ").Append(where);
        if (!string.IsNullOrWhiteSpace(orderBy)) sb.Append(" ORDER BY ").Append(orderBy);
        sb.Append(" LIMIT ").Append(limit).Append(" OFFSET ").Append(offset).Append(';');
        return Task.Run(() => ExecuteQueryCore(sb.ToString(), new QueryExecutionOptions { PageSize = limit }), cancellationToken);
    }

    public Task<long> CountTableRowsAsync(string? database, string? schema, string table, string? where, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            string sql = $"SELECT COUNT(*) FROM {QuoteIdent(table)}" + (string.IsNullOrWhiteSpace(where) ? "" : " WHERE " + where);
            QueryResult r = ExecuteQueryCore(sql, null);
            return long.TryParse(r.Rows.FirstOrDefault()?.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long c) ? c : 0;
        }, cancellationToken);
    }

    public Task<long> UpdateCellAsync(string? database, string? schema, string table, string column, string? newValue, IReadOnlyDictionary<string, string?> keyColumns, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            var sql = new StringBuilder("UPDATE ").Append(QuoteIdent(table)).Append(" SET ").Append(QuoteIdent(column)).Append(" = $nv");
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
            if (values.Count == 0)
            {
                QueryResult r0 = ExecuteQueryCore($"INSERT INTO {QuoteIdent(table)} DEFAULT VALUES", null);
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
            QueryResult r = ExecuteQueryCore($"INSERT INTO {QuoteIdent(table)} ({cols}) VALUES ({vals})", null, parameters.ToArray());
            return r.AffectedRows;
        }, cancellationToken);
    }

    public Task<long> DeleteRowsAsync(string? database, string? schema, string table, IReadOnlyList<IReadOnlyDictionary<string, string?>> keys, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            long total = 0;
            foreach (IReadOnlyDictionary<string, string?> key in keys)
            {
                var sql = new StringBuilder("DELETE FROM ").Append(QuoteIdent(table));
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

    public Task ExecuteDdlAsync(string sql, CancellationToken cancellationToken = default) =>
        Task.Run(() => ExecuteQueryCore(sql, null), cancellationToken).ContinueWith(_ => { }, cancellationToken, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    public Task<string?> GetObjectSourceAsync(string? database, string? schema, string name, string kind, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            QueryResult r = ExecuteQueryCore("SELECT sql FROM sqlite_master WHERE name = $n", null, ("$n", name));
            return r.Rows.Count > 0 ? r.Rows[0][0] : null;
        }, cancellationToken);
    }

    public Task<QueryResult> ExplainAsync(string sql, CancellationToken cancellationToken = default) =>
        Task.Run(() => ExecuteQueryCore("EXPLAIN QUERY PLAN " + sql, null), cancellationToken);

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
