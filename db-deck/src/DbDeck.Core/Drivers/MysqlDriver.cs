using System.Diagnostics;
using System.Globalization;
using System.Text;
using DbDeck.Core.Models;
using MySqlConnector;

namespace DbDeck.Core.Drivers;

/// <summary>MySQL / MariaDB 驱动（对应 dbx <c>dbx-driver-mysql</c>），基于 MySqlConnector。</summary>
public sealed class MysqlDriver : IDatabaseDriver
{
    public const int DefaultPort = 3306;

    public string DbType => "mysql";

    public string Name => "MySQL";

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
        string host = string.IsNullOrWhiteSpace(config.Host) ? "127.0.0.1" : config.Host.Trim();
        return new ConnectionEndpoint { Host = host, Port = config.Port > 0 ? config.Port : DefaultPort };
    }

    public async Task<IDatabaseSession> ConnectAsync(ConnectionConfig config, ConnectionEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        ConnectionEndpoint ep = string.IsNullOrWhiteSpace(endpoint.Host) ? BuildEndpoint(config) : endpoint;
        string host = string.IsNullOrWhiteSpace(ep.Host) ? "127.0.0.1" : ep.Host;
        int port = ep.Port > 0 ? ep.Port : (config.Port > 0 ? config.Port : DefaultPort);
        var csb = new MySqlConnectionStringBuilder
        {
            Server = host,
            Port = (uint)port,
            UserID = config.Username ?? string.Empty,
            Password = config.Password ?? string.Empty,
            Database = config.Database ?? string.Empty,
            ConnectionTimeout = (uint)Math.Max(1, config.ConnectTimeoutSecs > 0 ? config.ConnectTimeoutSecs : 15),
            Pooling = false,
            AllowUserVariables = true,
            AllowLoadLocalInfile = true,
            ConvertZeroDateTime = true,
            TreatTinyAsBoolean = false,
            UseAffectedRows = false,
            CharacterSet = string.IsNullOrWhiteSpace(config.Options.GetValueOrDefault("charset")) ? "utf8mb4" : config.Options["charset"],
        };
        SslMode sslMode = config.Ssl?.Mode ?? SslMode.Prefer;
        csb.SslMode = sslMode switch
        {
            SslMode.Disable => MySqlSslMode.Disabled,
            SslMode.Require => MySqlSslMode.Required,
            SslMode.VerifyCa => MySqlSslMode.VerifyCA,
            SslMode.VerifyIdentity => MySqlSslMode.VerifyFull,
            _ => MySqlSslMode.Preferred,
        };
        if (!string.IsNullOrWhiteSpace(config.CaCertPath)) csb.SslCa = config.CaCertPath;
        if (!string.IsNullOrWhiteSpace(config.ClientCertPath)) csb.SslCert = config.ClientCertPath;
        if (!string.IsNullOrWhiteSpace(config.ClientKeyPath)) csb.SslKey = config.ClientKeyPath;

        var conn = new MySqlConnection(csb.ConnectionString);
        try
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        string version = "MySQL";
        try
        {
            await using MySqlCommand cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT VERSION()";
            object? v = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            version = "MySQL " + Convert.ToString(v, CultureInfo.InvariantCulture);
        }
        catch { }
        var session = new MysqlSession(config, conn, version, string.IsNullOrWhiteSpace(config.Database) ? "" : config.Database.Trim());
        await session.ApplyInitialScriptAsync(config.InitScript, cancellationToken).ConfigureAwait(false);
        return session;
    }
}

/// <summary>MySQL 会话：封装 MySqlConnector 的异步 API。</summary>
public sealed class MysqlSession : IDatabaseSession
{
    private readonly MySqlConnection _conn;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _currentDatabase;
    private bool _disposed;

    public string ConnectionId { get; }
    public string ServerVersion { get; }
    public bool IsConnected => !_disposed && _conn.State == System.Data.ConnectionState.Open;
    public string CurrentDatabase
    {
        get
        {
            try
            {
                if (!_disposed && _conn.State == System.Data.ConnectionState.Open && _conn.Database.Length > 0)
                    _currentDatabase = _conn.Database;
            }
            catch { }
            return _currentDatabase;
        }
    }

    public MysqlSession(ConnectionConfig config, MySqlConnection conn, string version, string currentDatabase)
    {
        ConnectionId = config.Id;
        _conn = conn;
        ServerVersion = version;
        _currentDatabase = currentDatabase;
    }

    /// <summary>把 MySqlConnector 返回的原生列类型名映射为通用列类型（供测试直接验证映射规则）。</summary>
    internal static string MapNativeTypeForTest(string nativeType) => MapTypeName(nativeType);

    /// <summary>把 MySqlConnector 返回值转换为展示字符串（供测试直接验证值转换）。</summary>
    internal static string? ConvertValueForTest(object? value, string mappedType) => ConvertValue(value, mappedType);

    /// <summary>判断语句是否按查询结果集处理（供测试直接验证）。</summary>
    internal static bool IsQueryForTest(string sql) => IsQuery(sql);

    internal static (int? length, int? precision, int? scale) ParseColumnTypeForTest(string columnType, string dataType) =>
        ParseColumnType(columnType, dataType, new List<string?>());

    internal async Task ApplyInitialScriptAsync(string? sql, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sql)) return;
        await ExecuteMultiAsync(sql, null, ct).ConfigureAwait(false);
    }

    public async Task UseDatabaseAsync(string database, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(database)) return;
        await ExecuteQueryAsync("USE " + QuoteIdent(database.Trim()), null, cancellationToken).ConfigureAwait(false);
        _currentDatabase = database.Trim();
    }

    public async Task<QueryResult> ExecuteQueryAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options is { ReadOnly: true } && !IsQuery(sql))
            throw new InvalidOperationException("当前会话为只读模式，仅允许执行查询语句。");
        if (!string.IsNullOrWhiteSpace(options?.Database) && !string.Equals(options.Database, _currentDatabase, StringComparison.Ordinal))
            await UseDatabaseAsync(options.Database!, cancellationToken).ConfigureAwait(false);
        return await RunLockedCoreAsync(sql, options, cancellationToken, Array.Empty<(string, object?)>()).ConfigureAwait(false);
    }

    public async Task<List<SqlStatementResult>> ExecuteMultiAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default)
    {
        var results = new List<SqlStatementResult>();
        foreach (string stmt in SqlScriptSplitter.Split(sql))
        {
            if (string.IsNullOrWhiteSpace(stmt)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                QueryResult r = await RunLockedCtxAsync(stmt, options, cancellationToken).ConfigureAwait(false);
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
    }

    private static bool IsQuery(string sql)
    {
        string t = StripLeadingComments(sql);
        return t.StartsWith("select", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("with", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("show", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("describe", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("desc", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("explain", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("table", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("values", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("help", StringComparison.OrdinalIgnoreCase);
    }

    private static string StripLeadingComments(string sql)
    {
        int i = 0;
        string s = sql ?? "";
        while (i < s.Length)
        {
            if (char.IsWhiteSpace(s[i])) { i++; continue; }
            if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) return "";
                i = end + 2;
                continue;
            }
            if (s[i] == '-' && i + 2 < s.Length && s[i + 1] == '-' && (char.IsWhiteSpace(s[i + 2]) || s[i + 2] == '-'))
            {
                int nl = s.IndexOf('\n', i);
                if (nl < 0) return "";
                i = nl + 1;
                continue;
            }
            if (s[i] == '#')
            {
                int nl = s.IndexOf('\n', i);
                if (nl < 0) return "";
                i = nl + 1;
                continue;
            }
            break;
        }
        return s[i..];
    }

    private static string MapTypeName(string nativeType)
    {
        string t = (nativeType ?? "").Trim();
        int lt = t.IndexOf('<');
        if (lt > 0) t = t[..lt];
        string u = t.ToUpperInvariant();
        if (u.EndsWith("UNSIGNED", StringComparison.Ordinal)) u = u[..^8].Trim();
        return u switch
        {
            "TINYINT" or "BOOL" or "BOOLEAN" or "BIT" => "BOOLEAN",
            "SMALLINT" or "INT24" or "MEDIUMINT" or "INT" or "INTEGER" or "YEAR" => "INTEGER",
            "BIGINT" => "BIGINT",
            "DECIMAL" or "NUMERIC" or "DEC" or "FIXED" or "NEWDECIMAL" => "DECIMAL",
            "FLOAT" => "FLOAT",
            "DOUBLE" or "DOUBLE PRECISION" => "DOUBLE",
            "DATE" => "DATE",
            "DATETIME" or "TIMESTAMP" => "DATETIME",
            "TIME" => "TIME",
            "BINARY" or "VARBINARY" or "TINYBLOB" or "BLOB" or "MEDIUMBLOB" or "LONGBLOB" or "GEOMETRY" or "POINT" or "LINESTRING" or "POLYGON" or "MULTIPOINT" or "MULTILINESTRING" or "MULTIPOLYGON" or "GEOMETRYCOLLECTION" or "BYTE[]" or "SYSTEM.BYTE[]" => "BLOB",
            "JSON" => "JSON",
            "ENUM" or "SET" => "ENUM",
            "CHAR" or "VARCHAR" or "TINYTEXT" or "TEXT" or "MEDIUMTEXT" or "LONGTEXT" or "STRING" or "GUID" or "SYSTEM.GUID" or "SYSTEM.STRING" => "TEXT",
            _ => u.Length > 0 ? u : "TEXT",
        };
    }

    private static string? ConvertValue(object? value, string mappedType)
    {
        switch (value)
        {
            case null:
            case DBNull: return null;
            case byte[] bytes:
                return bytes.Length == 0 ? "" : "0x" + Convert.ToHexString(bytes).ToLowerInvariant();
            case sbyte sb: return sb.ToString(CultureInfo.InvariantCulture);
            case byte b: return b.ToString(CultureInfo.InvariantCulture);
            case short sh: return sh.ToString(CultureInfo.InvariantCulture);
            case ushort us: return us.ToString(CultureInfo.InvariantCulture);
            case int i: return i.ToString(CultureInfo.InvariantCulture);
            case uint ui: return ui.ToString(CultureInfo.InvariantCulture);
            case long l: return l.ToString(CultureInfo.InvariantCulture);
            case ulong ul: return ul.ToString(CultureInfo.InvariantCulture);
            case bool bo: return bo ? "1" : "0";
            case decimal m: return m.ToString(CultureInfo.InvariantCulture);
            case double d: return d.ToString("R", CultureInfo.InvariantCulture);
            case float f: return f.ToString("R", CultureInfo.InvariantCulture);
            case DateTime dt: return mappedType == "DATE" ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
            case TimeSpan ts: return ts.ToString();
            case Guid g: return g.ToString();
            case IFormattable formattable: return formattable.ToString(null, CultureInfo.InvariantCulture);
            default: return value.ToString();
        }
    }

    private string ResolveDb(string? database) =>
        string.IsNullOrWhiteSpace(database) ? CurrentDatabase : database!.Trim();

    private string ResolveTableRef(string? database, string? schema, string table)
    {
        string db = ResolveDb(database);
        if (string.IsNullOrWhiteSpace(schema)) schema = db;
        return string.IsNullOrWhiteSpace(schema) || schema.Equals(db, StringComparison.Ordinal)
            ? QuoteIdent(table)
            : QuoteIdent(schema!) + "." + QuoteIdent(table);
    }

    internal static string QuoteIdent(string ident) => "`" + ident.Replace("`", "``") + "`";

    private async Task<QueryResult> RunLockedAsync(string sql, QueryExecutionOptions? options, params (string name, object? value)[] parameters) =>
        await RunLockedCoreAsync(sql, options, CancellationToken.None, parameters).ConfigureAwait(false);

    private Task<QueryResult> RunLockedCtxAsync(string sql, QueryExecutionOptions? options, CancellationToken cancellationToken) =>
        RunLockedCoreAsync(sql, options, cancellationToken, Array.Empty<(string, object?)>());

    private async Task<QueryResult> RunLockedCoreAsync(string sql, QueryExecutionOptions? options, CancellationToken cancellationToken, (string name, object? value)[] parameters)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await ExecuteCoreImplAsync(sql, options, parameters, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<QueryResult> ExecuteCoreImplAsync(string sql, QueryExecutionOptions? options, (string name, object? value)[] parameters, CancellationToken ct)
    {
        bool query = IsQuery(sql);
        string effective = query ? sql : StripLeadingComments(sql);
        var sw = Stopwatch.StartNew();
        var result = new QueryResult { Statement = sql };
        await using MySqlCommand cmd = new(effective, _conn);
        if (options?.TimeoutSecs > 0) cmd.CommandTimeout = options.TimeoutSecs;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        int recordsAffected = -1;
        if (query)
        {
            await using MySqlDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            do
            {
                int startColumns = result.Columns.Count;
                int fieldCount = reader.FieldCount;
                for (int i = 0; i < fieldCount; i++)
                {
                    string name = reader.GetName(i);
                    if (string.IsNullOrEmpty(name)) name = "column_" + (i + 1).ToString(CultureInfo.InvariantCulture);
                    result.Columns.Add(name);
                    string typeName = "";
                    try { typeName = reader.GetDataTypeName(i); } catch { }
                    result.ColumnTypes.Add(MapTypeName(typeName));
                    result.ColumnSortables.Add(true);
                }
                long maxRows = options?.MaxRows ?? 0;
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var row = new List<string?>(startColumns + fieldCount);
                    var raw = new List<object?>(startColumns + fieldCount);
                    for (int i = 0; i < startColumns; i++) { row.Add(null); raw.Add(null); }
                    for (int i = 0; i < fieldCount; i++)
                    {
                        if (await reader.IsDBNullAsync(i, ct).ConfigureAwait(false))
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
                        result.Truncated = await reader.ReadAsync(ct).ConfigureAwait(false);
                        break;
                    }
                }
            } while (await reader.NextResultAsync(ct).ConfigureAwait(false));
            recordsAffected = reader.RecordsAffected;
        }
        else
        {
            recordsAffected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        result.AffectedRows = Math.Max(0, recordsAffected);
        result.ExecutionTimeMs = sw.Elapsed.TotalMilliseconds;
        return result;
    }

    public async Task<List<DatabaseInfo>> ListDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<DatabaseInfo>();
        QueryResult r = await RunLockedAsync(
            "SELECT SCHEMA_NAME, DEFAULT_CHARACTER_SET_NAME FROM information_schema.SCHEMATA ORDER BY SCHEMA_NAME", null).ConfigureAwait(false);
        foreach (List<string?> row in r.Rows)
        {
            if (row.Count == 0 || row[0] is null) continue;
            string name = row[0]!;
            list.Add(new DatabaseInfo { Name = name, Charset = row.Count > 1 ? row[1] : null, IsSystem = IsSystemSchema(name) });
        }
        return list;
    }

    private static bool IsSystemSchema(string name) =>
        name.Equals("information_schema", StringComparison.OrdinalIgnoreCase)
        || name.Equals("performance_schema", StringComparison.OrdinalIgnoreCase)
        || name.Equals("mysql", StringComparison.OrdinalIgnoreCase)
        || name.Equals("sys", StringComparison.OrdinalIgnoreCase);

    public async Task<List<SchemaInfo>> ListSchemasAsync(string? database, CancellationToken cancellationToken = default)
    {
        // MySQL 中 schema 与 database 等价。
        string db = ResolveDb(database);
        if (string.IsNullOrWhiteSpace(db)) return new List<SchemaInfo>();
        return new List<SchemaInfo> { new() { Name = db } };
    }

    public async Task<List<TableInfo>> ListTablesAsync(string? database, string? schema, CancellationToken cancellationToken = default)
    {
        string db = ResolveDb(string.IsNullOrWhiteSpace(schema) ? database : schema);
        if (string.IsNullOrWhiteSpace(db)) return new List<TableInfo>();
        var list = new List<TableInfo>();
        QueryResult r = await RunLockedAsync(
            "SELECT TABLE_NAME, TABLE_TYPE, ENGINE, TABLE_ROWS, TABLE_COLLATION, TABLE_COMMENT FROM information_schema.TABLES WHERE TABLE_SCHEMA = @db ORDER BY TABLE_TYPE, TABLE_NAME",
            null, ("@db", db)).ConfigureAwait(false);
        foreach (List<string?> row in r.Rows)
        {
            if (row.Count == 0 || row[0] is null) continue;
            string type = row.Count > 1 && row[1] is not null && row[1]!.Contains("VIEW", StringComparison.OrdinalIgnoreCase) ? "view" : "table";
            list.Add(new TableInfo
            {
                Name = row[0]!,
                Database = db,
                Schema = db,
                Type = type,
                Engine = row.Count > 2 ? row[2] : null,
                RowCount = row.Count > 3 && long.TryParse(row[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rc) ? rc : null,
                Collation = row.Count > 4 ? row[4] : null,
                Comment = row.Count > 5 && !string.IsNullOrEmpty(row[5]) ? row[5] : null,
            });
        }
        return list;
    }

    public async Task<List<TreeItem>> ListTableObjectsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        var list = new List<TreeItem>();
        string db = ResolveDb(string.IsNullOrWhiteSpace(schema) ? database : schema);
        try
        {
            QueryResult cols = await RunLockedAsync(
                "SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, COLUMN_KEY, COLUMN_DEFAULT FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @t ORDER BY ORDINAL_POSITION",
                null, ("@db", db), ("@t", table)).ConfigureAwait(false);
            foreach (List<string?> row in cols.Rows)
            {
                if (row.Count < 4 || row[0] is null) continue;
                bool pk = string.Equals(row[3], "PRI", StringComparison.OrdinalIgnoreCase);
                list.Add(new TreeItem
                {
                    Id = $"col:{table}:{row[0]}",
                    Label = row[0]!,
                    Kind = TreeNodeKind.Column,
                    ObjectName = table,
                    Database = db,
                    Meta = new() { ["type"] = row[1] ?? "", ["nullable"] = row[2] == "YES" ? "1" : "0", ["pk"] = pk ? "1" : "0", ["default"] = row.Count > 4 ? row[4] ?? "" : "" },
                });
            }
            QueryResult idx = await RunLockedAsync(
                "SELECT DISTINCT INDEX_NAME, NON_UNIQUE FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @t ORDER BY INDEX_NAME",
                null, ("@db", db), ("@t", table)).ConfigureAwait(false);
            foreach (List<string?> row in idx.Rows)
            {
                if (row.Count < 2 || row[0] is null) continue;
                list.Add(new TreeItem
                {
                    Id = $"idx:{table}:{row[0]}",
                    Label = row[0]!,
                    Kind = TreeNodeKind.Index,
                    ObjectName = table,
                    Database = db,
                    Meta = new() { ["unique"] = row[1] == "0" ? "1" : "0" },
                });
            }
        }
        catch { }
        return list;
    }

    public async Task<TableSchemaInfo> GetTableSchemaAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        string db = ResolveDb(string.IsNullOrWhiteSpace(schema) ? database : schema);
        string? createSql = await GetObjectSourceAsync(db, null, table, "table", cancellationToken).ConfigureAwait(false);
        var info = new TableSchemaInfo
        {
            Table = new TableInfo { Name = table, Database = db, Schema = db, Type = "table" },
            CreateSql = createSql,
        };
        QueryResult cols = await RunLockedAsync(
            "SELECT COLUMN_NAME, COLUMN_TYPE, DATA_TYPE, IS_NULLABLE, COLUMN_DEFAULT, COLUMN_KEY, EXTRA, COLUMN_COMMENT, CHARACTER_MAXIMUM_LENGTH, NUMERIC_PRECISION, NUMERIC_SCALE, CHARACTER_SET_NAME, ORDINAL_POSITION FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @t ORDER BY ORDINAL_POSITION",
            null, ("@db", db), ("@t", table)).ConfigureAwait(false);
        var pkColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexes = new Dictionary<string, IndexInfo>(StringComparer.OrdinalIgnoreCase);
        var indexOrder = new List<string>();
        QueryResult stats = await RunLockedAsync(
            "SELECT INDEX_NAME, NON_UNIQUE, SEQ_IN_INDEX, COLUMN_NAME, INDEX_TYPE FROM information_schema.STATISTICS WHERE TABLE_SCHEMA = @db AND TABLE_NAME = @t ORDER BY INDEX_NAME, SEQ_IN_INDEX",
            null, ("@db", db), ("@t", table)).ConfigureAwait(false);
        foreach (List<string?> row in stats.Rows)
        {
            if (row.Count < 4 || row[0] is null) continue;
            string indexName = row[0]!;
            bool nonUnique = row[1] != "0";
            string? columnName = row[3];
            bool primary = string.Equals(indexName, "PRIMARY", StringComparison.OrdinalIgnoreCase);
            if (primary && columnName is not null) pkColumns.Add(columnName);
            if (!indexes.TryGetValue(indexName, out IndexInfo? ix))
            {
                ix = new IndexInfo { Name = indexName, IsUnique = !nonUnique, IsPrimary = primary, Type = row.Count > 4 ? row[4] : null };
                indexes[indexName] = ix;
                indexOrder.Add(indexName);
            }
            if (columnName is not null) ix.Columns.Add(columnName!);
        }
        foreach (IndexInfo ix in indexes.Values)
            if (ix.IsUnique && !ix.IsPrimary && ix.Columns.Count == 1) uniqueColumns.Add(ix.Columns[0]);

        foreach (List<string?> row in cols.Rows)
        {
            if (row.Count < 8 || row[0] is null) continue;
            string columnName = row[0]!;
            string columnType = row[1] ?? "";
            string dataType = (row[2] ?? "").ToUpperInvariant();
            bool nullable = row[3] == "YES";
            string? defaultValue = string.IsNullOrEmpty(row[4]) ? null : row[4];
            string extra = row[6] ?? "";
            bool isPrimaryKey = pkColumns.Contains(columnName) || string.Equals(row[5], "PRI", StringComparison.OrdinalIgnoreCase);
            bool autoIncrement = extra.Contains("auto_increment", StringComparison.OrdinalIgnoreCase);
            (int? length, int? precision, int? scale) = ParseColumnType(columnType, dataType, row);
            info.Columns.Add(new ColumnInfo
            {
                Name = columnName,
                Type = SqliteSession.NormalizeDeclaredType(columnType),
                Nullable = nullable && !isPrimaryKey,
                DefaultValue = defaultValue,
                IsPrimaryKey = isPrimaryKey,
                IsUnique = uniqueColumns.Contains(columnName),
                IsAutoIncrement = autoIncrement || (isPrimaryKey && autoIncrement) || (isPrimaryKey && dataType == "BIGINT" && extra.Length == 0 && defaultValue is null),
                MaxLength = length,
                NumericPrecision = precision,
                NumericScale = scale,
                Comment = row[7],
                OrdinalPosition = info.Columns.Count + 1,
            });
        }
        foreach (string name in indexOrder)
            info.Indexes.Add(indexes[name]);
        try
        {
            QueryResult fks = await RunLockedAsync(
                "SELECT k.CONSTRAINT_NAME, k.COLUMN_NAME, k.REFERENCED_TABLE_SCHEMA, k.REFERENCED_TABLE_NAME, k.REFERENCED_COLUMN_NAME, r.UPDATE_RULE, r.DELETE_RULE, k.ORDINAL_POSITION FROM information_schema.KEY_COLUMN_USAGE k JOIN information_schema.REFERENTIAL_CONSTRAINTS r ON r.CONSTRAINT_SCHEMA = k.CONSTRAINT_SCHEMA AND r.CONSTRAINT_NAME = k.CONSTRAINT_NAME WHERE k.TABLE_SCHEMA = @db AND k.TABLE_NAME = @t AND k.REFERENCED_TABLE_NAME IS NOT NULL ORDER BY k.CONSTRAINT_NAME, k.ORDINAL_POSITION",
                null, ("@db", db), ("@t", table)).ConfigureAwait(false);
            var fkMap = new Dictionary<string, ForeignKeyInfo>(StringComparer.OrdinalIgnoreCase);
            var fkOrder = new List<string>();
            foreach (List<string?> row in fks.Rows)
            {
                if (row.Count < 7 || row[0] is null) continue;
                string constraint = row[0]!;
                if (!fkMap.TryGetValue(constraint, out ForeignKeyInfo? fk))
                {
                    fk = new ForeignKeyInfo
                    {
                        Name = constraint,
                        ReferencedTable = row[3] ?? "",
                        ReferencedSchema = row[2],
                        OnUpdate = row[5],
                        OnDelete = row[6],
                    };
                    fkMap[constraint] = fk;
                    fkOrder.Add(constraint);
                }
                if (row[1] is not null) fk.Columns.Add(row[1]!);
                if (row[4] is not null) fk.ReferencedColumns.Add(row[4]!);
            }
            foreach (string name in fkOrder) info.ForeignKeys.Add(fkMap[name]);
        }
        catch { }
        return info;
    }

    private static (int? length, int? precision, int? scale) ParseColumnType(string columnType, string dataType, List<string?> row)
    {
        (int? a, int? b, int? c) = SqliteSession.ParseTypeLength(columnType);
        int? charLen = TryInt(row.Count > 8 ? row[8] : null);
        int? numPrec = TryInt(row.Count > 9 ? row[9] : null);
        int? numScale = TryInt(row.Count > 10 ? row[10] : null);
        return dataType switch
        {
            "VARCHAR" or "CHAR" or "ENUM" or "SET" => (charLen ?? a, numPrec, numScale),
            "DECIMAL" or "NUMERIC" => (charLen ?? a, numPrec ?? b, numScale ?? c),
            "INT" or "INTEGER" or "BIGINT" or "SMALLINT" or "MEDIUMINT" or "TINYINT" => (charLen, numPrec, numScale ?? c),
            _ => (charLen ?? a, numPrec, numScale),
        };
    }

    private static int? TryInt(string? s) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;

    public async Task<List<ColumnInfo>> GetColumnsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        TableSchemaInfo info = await GetTableSchemaAsync(database, schema, table, cancellationToken).ConfigureAwait(false);
        return info.Columns;
    }

    public async Task<QueryResult> GetTableDataAsync(string? database, string? schema, string table, int limit, int offset, string? orderBy, string? where, CancellationToken cancellationToken = default)
    {
        string db = ResolveDb(database);
        var sb = new StringBuilder();
        sb.Append("SELECT * FROM ").Append(ResolveTableRef(db, schema, table));
        if (!string.IsNullOrWhiteSpace(where)) sb.Append(" WHERE ").Append(where);
        if (!string.IsNullOrWhiteSpace(orderBy)) sb.Append(" ORDER BY ").Append(orderBy);
        sb.Append(" LIMIT ").Append(Math.Max(0, limit)).Append(" OFFSET ").Append(Math.Max(0, offset));
        return await ExecuteQueryAsync(sb.ToString(), new QueryExecutionOptions { PageSize = limit, MaxRows = limit, Database = db }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> CountTableRowsAsync(string? database, string? schema, string table, string? where, CancellationToken cancellationToken = default)
    {
        string db = ResolveDb(database);
        string sql = "SELECT COUNT(*) FROM " + ResolveTableRef(db, schema, table) + (string.IsNullOrWhiteSpace(where) ? "" : " WHERE " + where);
        QueryResult r = await RunLockedCtxAsync(sql, null, cancellationToken).ConfigureAwait(false);
        return long.TryParse(r.Rows.FirstOrDefault()?.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long c) ? c : 0;
    }

    public Task<long> UpdateCellAsync(string? database, string? schema, string table, string column, string? newValue, IReadOnlyDictionary<string, string?> keyColumns, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("MySQL 驱动暂不支持数据编辑。");

    public Task<long> InsertRowAsync(string? database, string? schema, string table, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("MySQL 驱动暂不支持数据编辑。");

    public Task<long> DeleteRowsAsync(string? database, string? schema, string table, IReadOnlyList<IReadOnlyDictionary<string, string?>> keys, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("MySQL 驱动暂不支持数据编辑。");

    public async Task ExecuteDdlAsync(string sql, CancellationToken cancellationToken = default)
    {
        await ExecuteQueryAsync(sql, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetObjectSourceAsync(string? database, string? schema, string name, string kind, CancellationToken cancellationToken = default)
    {
        string db = ResolveDb(string.IsNullOrWhiteSpace(schema) ? database : schema);
        if (string.IsNullOrWhiteSpace(db)) return null;
        string k = string.IsNullOrWhiteSpace(kind) ? "table" : kind.ToLowerInvariant();
        string qualified = QuoteIdent(db) + "." + QuoteIdent(name);
        string probe = k switch
        {
            "trigger" => "SHOW CREATE TRIGGER " + qualified,
            "procedure" => "SHOW CREATE PROCEDURE " + qualified,
            "function" => "SHOW CREATE FUNCTION " + qualified,
            _ => "SHOW CREATE TABLE " + qualified,
        };
        try
        {
            QueryResult r = await RunLockedCtxAsync(probe, null, cancellationToken).ConfigureAwait(false);
            if (r.Rows.Count == 0 || r.Rows[0].Count == 0) return null;
            List<string?> row = r.Rows[0];
            if (k is "trigger" or "procedure" or "function")
                return row.Count > 2 ? row[2] : null;
            if (k == "view") return row.Count > 1 ? row[1] : row[0];
            // SHOW CREATE TABLE 的结果依次为 Table / Create Table；取包含 CREATE 的长文本。
            string? best = null;
            foreach (string? cell in row)
            {
                if (string.IsNullOrEmpty(cell)) continue;
                if (best is null || cell!.Length > best.Length) best = cell;
            }
            return best;
        }
        catch
        {
            return null;
        }
    }

    public async Task<QueryResult> ExplainAsync(string sql, CancellationToken cancellationToken = default)
    {
        string trimmed = StripLeadingComments(sql).Trim();
        string planSql = trimmed.StartsWith("explain", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("analyze", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : "EXPLAIN " + trimmed;
        return await ExecuteQueryAsync(planSql, null, cancellationToken).ConfigureAwait(false);
    }

    public Task<QueryResult?> FetchMoreAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<QueryResult?>(null);

    public Task CloseQuerySessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await _conn.DisposeAsync().ConfigureAwait(false); } catch { }
        _gate.Dispose();
    }
}

