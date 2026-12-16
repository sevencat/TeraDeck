using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using DbDeck.Core.Models;
using Npgsql;

namespace DbDeck.Core.Drivers;

/// <summary>PostgreSQL 驱动（对应 dbx <c>dbx-driver-postgres</c>），基于 Npgsql。</summary>
public sealed class PostgresDriver : IDatabaseDriver
{
    public const int DefaultPort = 5432;

    public string DbType => "postgres";

    public string Name => "PostgreSQL";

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
            return new ConnectionTestResult { Success = false, Message = PostgresSession.FormatErrorForTest(ex), LatencyMs = sw.Elapsed.TotalMilliseconds };
        }
    }

    public static ConnectionEndpoint BuildEndpoint(ConnectionConfig config)
    {
        string host = string.IsNullOrWhiteSpace(config.Host) ? "127.0.0.1" : config.Host.Trim();
        return new ConnectionEndpoint { Host = host, Port = config.Port > 0 ? config.Port : DefaultPort };
    }

    public static NpgsqlConnectionStringBuilder BuildConnectionString(ConnectionConfig config, ConnectionEndpoint endpoint)
    {
        ConnectionEndpoint ep = string.IsNullOrWhiteSpace(endpoint.Host) ? BuildEndpoint(config) : endpoint;
        string host = string.IsNullOrWhiteSpace(ep.Host) ? "127.0.0.1" : ep.Host;
        int port = ep.Port > 0 ? ep.Port : (config.Port > 0 ? config.Port : DefaultPort);
        var csb = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port,
            Username = config.Username ?? string.Empty,
            Password = config.Password ?? string.Empty,
            Database = string.IsNullOrWhiteSpace(config.Database) ? "postgres" : config.Database.Trim(),
            Timeout = Math.Max(1, config.ConnectTimeoutSecs > 0 ? config.ConnectTimeoutSecs : 15),
            Pooling = false,
            ApplicationName = "DbDeck",
            IncludeErrorDetail = true,
        };
        if (!string.IsNullOrWhiteSpace(config.DefaultSchema)) csb.SearchPath = config.DefaultSchema!.Trim();
        DbDeck.Core.Models.SslMode sslMode = config.Ssl?.Mode ?? DbDeck.Core.Models.SslMode.Disable;
        csb.SslMode = sslMode switch
        {
            DbDeck.Core.Models.SslMode.Disable => Npgsql.SslMode.Disable,
            DbDeck.Core.Models.SslMode.Require => Npgsql.SslMode.Require,
            DbDeck.Core.Models.SslMode.VerifyCa => Npgsql.SslMode.VerifyCA,
            DbDeck.Core.Models.SslMode.VerifyIdentity => Npgsql.SslMode.VerifyFull,
            _ => Npgsql.SslMode.Prefer,
        };
        if (!string.IsNullOrWhiteSpace(config.CaCertPath)) csb.RootCertificate = config.CaCertPath;
        if (!string.IsNullOrWhiteSpace(config.ClientCertPath)) csb.SslCertificate = config.ClientCertPath;
        if (!string.IsNullOrWhiteSpace(config.ClientKeyPath)) csb.SslKey = config.ClientKeyPath;
        if (config.KeepaliveIntervalSecs > 0) csb.KeepAlive = config.KeepaliveIntervalSecs;
        if (config.Options.TryGetValue("search_path", out string? sp) && !string.IsNullOrWhiteSpace(sp)) csb.SearchPath = sp;
        if (config.Options.TryGetValue("application_name", out string? an) && !string.IsNullOrWhiteSpace(an)) csb.ApplicationName = an;
        if (!string.IsNullOrWhiteSpace(config.UrlParams))
        {
            foreach (string pair in config.UrlParams.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string key = Uri.UnescapeDataString(pair[..eq]).Trim().ToLowerInvariant();
                string val = Uri.UnescapeDataString(pair[(eq + 1)..]).Trim();
                if (val.Length == 0) continue;
                switch (key)
                {
                    case "sslmode":
                        csb.SslMode = val.ToLowerInvariant() switch
                        {
                            "disable" => Npgsql.SslMode.Disable,
                            "allow" or "prefer" => Npgsql.SslMode.Prefer,
                            "require" => Npgsql.SslMode.Require,
                            "verify-ca" => Npgsql.SslMode.VerifyCA,
                            "verify-full" => Npgsql.SslMode.VerifyFull,
                            _ => csb.SslMode,
                        };
                        break;
                    case "application_name": csb.ApplicationName = val; break;
                    case "connect_timeout":
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int urlTimeout) && urlTimeout > 0) csb.Timeout = urlTimeout;
                        break;
                    case "options": csb.Options = val; break;
                    case "channel_binding":
                        if (Enum.TryParse(val.Replace("-", "", StringComparison.Ordinal), true, out ChannelBinding cb) && Enum.IsDefined(cb)) csb.ChannelBinding = cb;
                        break;
                    case "search_path": csb.SearchPath = val; break;
                }
            }
        }
        return csb;
    }

    public async Task<IDatabaseSession> ConnectAsync(ConnectionConfig config, ConnectionEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        NpgsqlConnectionStringBuilder csb = BuildConnectionString(config, endpoint);
        var conn = new NpgsqlConnection(csb.ConnectionString);
        try
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        string version = "PostgreSQL";
        try
        {
            version = "PostgreSQL " + conn.PostgreSqlVersion.ToString(3);
        }
        catch { }
        var session = new PostgresSession(config, conn, version, csb.Database ?? "");
        await session.ApplyInitialScriptAsync(config.InitScript, cancellationToken).ConfigureAwait(false);
        return session;
    }
}

/// <summary>PostgreSQL 会话：封装 Npgsql 的异步 API。</summary>
public sealed class PostgresSession : IDatabaseSession
{
    private readonly NpgsqlConnection _conn;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _currentDatabase;
    private bool _disposed;

    public string ConnectionId { get; }
    public string ServerVersion { get; }
    public bool IsConnected => !_disposed && _conn.State == ConnectionState.Open;
    public string CurrentDatabase => _currentDatabase;

    public PostgresSession(ConnectionConfig config, NpgsqlConnection conn, string version, string currentDatabase)
    {
        ConnectionId = config.Id;
        _conn = conn;
        ServerVersion = version;
        _currentDatabase = currentDatabase;
    }

    /// <summary>把 PostgreSQL 原生类型名映射为通用列类型（对应 dbx <c>classify_pg_type</c>，供测试直接验证）。</summary>
    internal static string MapNativeTypeForTest(string nativeType) => MapTypeName(nativeType);

    internal static string? ConvertValueForTest(object? value, string mappedType) => ConvertValue(value, mappedType);

    internal static bool IsQueryForTest(string sql) => IsQuery(sql);

    internal static string QuoteIdentForTest(string ident) => QuoteIdent(ident);

    internal static (int? length, int? precision, int? scale) ParseColumnTypeForTest(string dataType, int? maxLen, int? prec, int? scale) =>
        ParseColumnType(dataType, maxLen, prec, scale);

    internal static string FormatErrorForTest(Exception ex) => FormatError(ex);

    internal async Task ApplyInitialScriptAsync(string? sql, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sql)) return;
        await ExecuteMultiAsync(sql, null, ct).ConfigureAwait(false);
    }

    public async Task UseDatabaseAsync(string database, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(database)) return;
        string target = database.Trim();
        if (string.Equals(target, _currentDatabase, StringComparison.Ordinal)) return;
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await _conn.ChangeDatabaseAsync(target, cancellationToken).ConfigureAwait(false);
            _currentDatabase = target;
        }
        finally { _gate.Release(); }
    }

    public async Task<QueryResult> ExecuteQueryAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options is { ReadOnly: true } && !IsQuery(sql))
            throw new InvalidOperationException("当前会话为只读模式，仅允许执行查询语句。");
        if (!string.IsNullOrWhiteSpace(options?.Database) && !string.Equals(options.Database!.Trim(), _currentDatabase, StringComparison.Ordinal))
            await UseDatabaseAsync(options.Database!, cancellationToken).ConfigureAwait(false);
        return await RunLockedCtxAsync(sql, options, cancellationToken).ConfigureAwait(false);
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
                results.Add(new SqlStatementResult { Statement = stmt, Error = FormatError(ex), Success = false });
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
            || t.StartsWith("values", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("table", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("explain", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("fetch", StringComparison.OrdinalIgnoreCase);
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
            if (s[i] == '-' && i + 1 < s.Length && s[i + 1] == '-' && (i + 2 >= s.Length || char.IsWhiteSpace(s[i + 2]) || s[i + 2] == '-'))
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
        string u = (nativeType ?? "").Trim().ToUpperInvariant();
        if (u.EndsWith("[]", StringComparison.Ordinal)) return "ARRAY";
        int lt = u.IndexOf('<');
        if (lt > 0) u = u[..lt];
        int sp = u.IndexOf(' ');
        string temporalName = sp > 0 ? u[..sp] : u;
        // 对应 dbx classify_pg_type：时间关键字优先于数组/向量判定，再退化到 ARRAY / VECTOR。
        string temporalBody = temporalName.StartsWith('_') ? temporalName[1..] : temporalName;
        if (u == "BYTEA") return "BLOB";
        if (u is "JSON" or "JSONB") return "JSON";
        if (u == "BOOL") return "BOOLEAN";
        if (u == "POINT") return "POINT";
        if (u == "INTERVAL") return "INTERVAL";
        if (u == "DATERANGE") return "DATERANGE";
        if (temporalBody.Contains("TIMESTAMP", StringComparison.Ordinal) || temporalBody is "DATE" or "TIME" or "TIMETZ" || temporalBody.Contains("INTERVAL", StringComparison.Ordinal))
        {
            if (u.StartsWith('_')) return "ARRAY";
            if (u.StartsWith("VECTOR(", StringComparison.Ordinal) || u == "VECTOR") return "VECTOR";
            return temporalBody switch
            {
                "DATE" => "DATE",
                "TIME" or "TIMETZ" => "TIME",
                "INTERVAL" => "INTERVAL",
                _ => "DATETIME",
            };
        }
        if (u == "MONEY") return "MONEY";
        if (u is "NUMERIC" or "DECIMAL") return "DECIMAL";
        if (u == "UUID") return "UUID";
        if (u is "INET" or "CIDR") return "INET";
        if (u is "MACADDR" or "MACADDR8") return "MACADDR";
        if (u is "BIT" or "VARBIT") return "BIT";
        if (u == "TSVECTOR") return "TSVECTOR";
        if (u is "OID" or "XID" or "CID") return "INTEGER";
        if (u.StartsWith('_')) return "ARRAY";
        if (u == "VECTOR" || u.StartsWith("VECTOR(", StringComparison.Ordinal)) return "VECTOR";
        if (u is "GEOMETRY" or "GEOGRAPHY") return "GEOMETRY";
        return u switch
        {
            "INT2" or "SMALLINT" or "SMALLSERIAL" => "INTEGER",
            "INT4" or "INT" or "INTEGER" or "SERIAL" => "INTEGER",
            "INT8" or "BIGINT" or "BIGSERIAL" => "BIGINT",
            "FLOAT4" or "REAL" => "FLOAT",
            "FLOAT8" or "DOUBLE PRECISION" => "DOUBLE",
            "TEXT" or "VARCHAR" or "CHARACTER VARYING" or "CHARACTER" or "CHAR" or "BPCHAR" or "NAME" or "CITEXT" or "XML" or "UNKNOWN" => "TEXT",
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
            case bool bo: return bo ? "true" : "false";
            case sbyte sb: return sb.ToString(CultureInfo.InvariantCulture);
            case byte b: return b.ToString(CultureInfo.InvariantCulture);
            case short sh: return sh.ToString(CultureInfo.InvariantCulture);
            case ushort us: return us.ToString(CultureInfo.InvariantCulture);
            case int i: return i.ToString(CultureInfo.InvariantCulture);
            case uint ui: return ui.ToString(CultureInfo.InvariantCulture);
            case long l: return l.ToString(CultureInfo.InvariantCulture);
            case ulong ul: return ul.ToString(CultureInfo.InvariantCulture);
            case decimal m: return m.ToString(CultureInfo.InvariantCulture);
            case double d: return d.ToString("R", CultureInfo.InvariantCulture);
            case float f: return f.ToString("R", CultureInfo.InvariantCulture);
            case DateTime dt: return mappedType == "DATE" ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
            case DateTimeOffset dto: return dto.ToString("yyyy-MM-dd HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture).Replace(".000000", "", StringComparison.Ordinal);
            case DateOnly dateOnly: return dateOnly.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            case TimeOnly timeOnly: return timeOnly.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
            case TimeSpan ts: return ts.ToString();
            case Guid g: return g.ToString();
            case IPAddress ip: return ip.ToString();
            case PhysicalAddress mac: return string.Join(':', mac.GetAddressBytes().Select(x => x.ToString("x2", CultureInfo.InvariantCulture)));
            case JsonDocument jd: return jd.RootElement.GetRawText();
            case System.Collections.BitArray bit:
                {
                    var bits = new StringBuilder(bit.Length);
                    for (int i = bit.Length - 1; i >= 0; i--) bits.Append(bit[i] ? '1' : '0');
                    return bits.ToString();
                }
            case Array arr:
                {
                    var sb = new StringBuilder();
                    foreach (object? item in arr)
                    {
                        if (sb.Length > 0) sb.Append(", ");
                        sb.Append(item is null ? "NULL" : ConvertValue(item, mappedType) ?? "NULL");
                    }
                    return sb.ToString();
                }
            case IFormattable formattable: return formattable.ToString(null, CultureInfo.InvariantCulture);
            default: return value.ToString();
        }
    }

    /// <summary>把数据库错误格式化为 dbx 风格的 <c>message (SQLSTATE xxxxx)</c>。</summary>
    internal static string FormatError(Exception ex)
    {
        if (ex is PostgresException pe)
        {
            string text = pe.MessageText ?? pe.Message;
            if (!string.IsNullOrEmpty(pe.Detail)) text += "\nDETAIL: " + pe.Detail;
            if (!string.IsNullOrEmpty(pe.Hint)) text += "\nHINT: " + pe.Hint;
            return $"{text} (SQLSTATE {pe.SqlState})";
        }
        if (ex is NpgsqlException ne && ne.InnerException is not null)
            return $"{ne.Message} ({ne.InnerException.Message})";
        return ex.Message;
    }

    private string ResolveDb(string? database) =>
        string.IsNullOrWhiteSpace(database) ? CurrentDatabase : database!.Trim();

    private string ResolveSchema(string? schema) =>
        !string.IsNullOrWhiteSpace(schema) ? schema!.Trim() : "public";

    private static string ResolveTableRef(string? schema, string table) =>
        string.IsNullOrWhiteSpace(schema) || schema.Equals("public", StringComparison.OrdinalIgnoreCase)
            ? QuoteIdent(table)
            : QuoteIdent(schema!) + "." + QuoteIdent(table);

    internal static string QuoteIdent(string ident) => "\"" + ident.Replace("\"", "\"\"") + "\"";

    private Task<QueryResult> RunLockedAsync(string sql, QueryExecutionOptions? options, params (string name, object? value)[] parameters) =>
        RunLockedCoreAsync(sql, options, CancellationToken.None, parameters);

    private Task<QueryResult> RunLockedCtxAsync(string sql, QueryExecutionOptions? options, CancellationToken cancellationToken) =>
        RunLockedCoreAsync(sql, options, cancellationToken, Array.Empty<(string, object?)>());

    private Task<QueryResult> RunLockedCtxAsync(string sql, QueryExecutionOptions? options, CancellationToken cancellationToken, params (string name, object? value)[] parameters) =>
        RunLockedCoreAsync(sql, options, cancellationToken, parameters);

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
        await using NpgsqlCommand cmd = new(effective, _conn);
        if (options?.TimeoutSecs > 0) cmd.CommandTimeout = options.TimeoutSecs;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        int recordsAffected;
        try
        {
            if (query)
            {
                await using NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                do
                {
                    int startColumns = result.Columns.Count;
                    int fieldCount = reader.FieldCount;
                    for (int i = 0; i < fieldCount; i++)
                    {
                        string name = reader.GetName(i);
                        if (string.IsNullOrEmpty(name)) name = "column_" + (i + 1).ToString(CultureInfo.InvariantCulture);
                        string typeName = "";
                        try { typeName = reader.GetDataTypeName(i); } catch { }
                        string mapped = MapTypeName(typeName);
                        if (mapped is "POINT" or "GEOMETRY") result.SpatialColumns.Add(startColumns + i);
                        result.Columns.Add(name);
                        result.ColumnTypes.Add(mapped);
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
                            if (v is NpgsqlTypes.NpgsqlPoint or NpgsqlTypes.NpgsqlBox or NpgsqlTypes.NpgsqlLine or NpgsqlTypes.NpgsqlLSeg or NpgsqlTypes.NpgsqlPath or NpgsqlTypes.NpgsqlPolygon or NpgsqlTypes.NpgsqlCircle)
                                v = v.ToString() ?? "";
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
        }
        catch (PostgresException pe) when (pe.SqlState != "57014" || !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(FormatError(pe), pe);
        }
        result.AffectedRows = Math.Max(0, recordsAffected);
        result.ExecutionTimeMs = sw.Elapsed.TotalMilliseconds;
        return result;
    }

    private static bool IsSystemSchema(string name) =>
        name.Equals("pg_catalog", StringComparison.OrdinalIgnoreCase)
        || name.Equals("information_schema", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("pg_toast", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("pg_temp", StringComparison.OrdinalIgnoreCase);

    public async Task<List<DatabaseInfo>> ListDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<DatabaseInfo>();
        QueryResult r = await RunLockedCtxAsync(
            "SELECT d.datname, pg_encoding_to_char(d.encoding), CASE WHEN pg_catalog.has_database_privilege(d.datname, 'CONNECT') THEN pg_catalog.pg_size_pretty(pg_catalog.pg_database_size(d.datname)) ELSE NULL END, d.datallowconn, pg_catalog.shobj_description(d.oid, 'pg_database') FROM pg_catalog.pg_database d ORDER BY d.datname",
            null, cancellationToken).ConfigureAwait(false);
        foreach (List<string?> row in r.Rows)
        {
            if (row.Count == 0 || row[0] is null) continue;
            string name = row[0]!;
            list.Add(new DatabaseInfo
            {
                Name = name,
                Charset = row.Count > 1 ? row[1] : null,
                Comment = row.Count > 4 ? row[4] : null,
                IsSystem = name is "postgres" || name.StartsWith("template", StringComparison.OrdinalIgnoreCase),
            });
        }
        return list;
    }

    public async Task<List<SchemaInfo>> ListSchemasAsync(string? database, CancellationToken cancellationToken = default)
    {
        var list = new List<SchemaInfo>();
        try
        {
            if (!string.IsNullOrWhiteSpace(database) && !string.Equals(database!.Trim(), _currentDatabase, StringComparison.Ordinal))
                await UseDatabaseAsync(database!, cancellationToken).ConfigureAwait(false);
            QueryResult r = await RunLockedCtxAsync(
                "SELECT n.nspname, pg_catalog.pg_get_userbyid(n.nspowner) FROM pg_catalog.pg_namespace n WHERE n.nspname NOT LIKE 'pg\\_%' ESCAPE '\\' AND n.nspname <> 'information_schema' ORDER BY n.nspname",
                null, cancellationToken).ConfigureAwait(false);
            // 含系统 schema 时也全部列出（由 UI 决定是否显示系统对象）。
            if (r.Rows.Count == 0)
            {
                r = await RunLockedCtxAsync(
                    "SELECT n.nspname, pg_catalog.pg_get_userbyid(n.nspowner) FROM pg_catalog.pg_namespace n ORDER BY n.nspname",
                    null, cancellationToken).ConfigureAwait(false);
            }
            foreach (List<string?> row in r.Rows)
            {
                if (row.Count == 0 || row[0] is null) continue;
                list.Add(new SchemaInfo { Name = row[0]!, Owner = row.Count > 1 ? row[1] : null });
            }
        }
        catch { }
        return list;
    }

    public async Task<List<TableInfo>> ListTablesAsync(string? database, string? schema, CancellationToken cancellationToken = default)
    {
        var list = new List<TableInfo>();
        string? targetDb = !string.IsNullOrWhiteSpace(database) ? database!.Trim() : null;
        if (targetDb is not null && !string.Equals(targetDb, _currentDatabase, StringComparison.Ordinal))
        {
            try { await UseDatabaseAsync(targetDb, cancellationToken).ConfigureAwait(false); } catch { }
        }
        string sch = string.IsNullOrWhiteSpace(schema) ? "public" : schema!.Trim();
        try
        {
            QueryResult r = await RunLockedCtxAsync(
                "SELECT c.relname, c.relkind::text, pg_catalog.pg_get_userbyid(c.relowner), pg_catalog.obj_description(c.oid, 'pg_class'), CASE WHEN c.relkind IN ('r', 'm', 'p') AND c.reltuples >= 0 THEN c.reltuples::bigint ELSE NULL END FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relkind IN ('r', 'p', 'v', 'm', 'f') ORDER BY CASE c.relkind WHEN 'v' THEN 1 WHEN 'm' THEN 2 ELSE 0 END, c.relname",
                null, cancellationToken, ("@schema", sch)).ConfigureAwait(false);
            foreach (List<string?> row in r.Rows)
            {
                if (row.Count < 2 || row[0] is null) continue;
                string relkind = row[1] ?? "";
                list.Add(new TableInfo
                {
                    Name = row[0]!,
                    Database = targetDb ?? _currentDatabase,
                    Schema = sch,
                    Type = relkind is "v" or "m" ? "view" : relkind == "f" ? "foreign table" : relkind == "p" ? "partitioned table" : "table",
                    Engine = relkind switch { "r" => "heap", "p" => "partitioned", "v" => "view", "m" => "materialized view", "f" => "foreign", _ => relkind },
                    RowCount = row.Count > 4 && long.TryParse(row[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rc) ? rc : null,
                    Comment = row.Count > 3 && !string.IsNullOrEmpty(row[3]) ? row[3] : null,
                });
            }
        }
        catch { }
        return list;
    }

    private static string? KindToDbKind(string kind) => kind.ToLowerInvariant() switch
    {
        "view" or "matview" => "view",
        _ => "table",
    };

    public async Task<List<TreeItem>> ListTableObjectsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        var list = new List<TreeItem>();
        string sch = ResolveSchema(schema);
        string? db = !string.IsNullOrWhiteSpace(database) ? database!.Trim() : null;
        try
        {
            QueryResult cols = await RunLockedCtxAsync(
                "SELECT a.attname, pg_catalog.format_type(a.atttypid, a.atttypmod), NOT a.attnotnull, x.attnum > 0 AS is_pk, pg_catalog.pg_get_expr(d.adbin, d.adrelid) FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid = a.attrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum LEFT JOIN (SELECT i.indrelid, unnest(i.indkey) AS attnum, 1 AS attnum_pk FROM pg_catalog.pg_index i WHERE i.indisprimary) x ON x.indrelid = a.attrelid AND x.attnum = a.attnum WHERE n.nspname = @schema AND c.relname = @table AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum",
                null, cancellationToken, ("@schema", sch), ("@table", table)).ConfigureAwait(false);
            foreach (List<string?> row in cols.Rows)
            {
                if (row.Count < 4 || row[0] is null) continue;
                list.Add(new TreeItem
                {
                    Id = $"col:{table}:{row[0]}",
                    Label = row[0]!,
                    Kind = TreeNodeKind.Column,
                    Database = db,
                    Schema = sch,
                    ObjectName = table,
                    Meta = new() { ["type"] = row[1] ?? "", ["nullable"] = row[2] == "t" ? "1" : "0", ["pk"] = row[3] == "t" ? "1" : "0", ["default"] = row.Count > 4 ? row[4] ?? "" : "" },
                });
            }
            QueryResult idx = await RunLockedCtxAsync(
                "SELECT i.relname, ix.indisunique, ix.indisprimary, am.amname FROM pg_catalog.pg_index ix JOIN pg_catalog.pg_class c ON c.oid = ix.indrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace JOIN pg_catalog.pg_class i ON i.oid = ix.indexrelid JOIN pg_catalog.pg_am am ON am.oid = i.relam WHERE n.nspname = @schema AND c.relname = @table ORDER BY i.relname",
                null, cancellationToken, ("@schema", sch), ("@table", table)).ConfigureAwait(false);
            foreach (List<string?> row in idx.Rows)
            {
                if (row.Count < 3 || row[0] is null) continue;
                list.Add(new TreeItem
                {
                    Id = $"idx:{table}:{row[0]}",
                    Label = row[0]!,
                    Kind = TreeNodeKind.Index,
                    Database = db,
                    Schema = sch,
                    ObjectName = table,
                    Meta = new() { ["unique"] = row[1] == "t" ? "1" : "0", ["primary"] = row[2] == "t" ? "1" : "0", ["method"] = row.Count > 3 ? row[3] ?? "" : "" },
                });
            }
            QueryResult trig = await RunLockedCtxAsync(
                "SELECT t.tgname FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relname = @table AND NOT t.tgisinternal ORDER BY t.tgname",
                null, cancellationToken, ("@schema", sch), ("@table", table)).ConfigureAwait(false);
            foreach (List<string?> row in trig.Rows)
            {
                if (row.Count == 0 || row[0] is null) continue;
                list.Add(new TreeItem
                {
                    Id = $"trg:{table}:{row[0]}",
                    Label = row[0]!,
                    Kind = TreeNodeKind.Trigger,
                    Database = db,
                    Schema = sch,
                    ObjectName = table,
                    HasChildren = false,
                });
            }
        }
        catch { }
        return list;
    }

    public async Task<TableSchemaInfo> GetTableSchemaAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        string sch = ResolveSchema(schema);
        string? targetDb = !string.IsNullOrWhiteSpace(database) ? database!.Trim() : _currentDatabase;
        string kind = await ResolveRelationKindAsync(sch, table, cancellationToken).ConfigureAwait(false);
        string? createSql = await TryGetObjectSourceAsync(sch, table, KindToDbKind(kind) ?? "table", cancellationToken).ConfigureAwait(false);
        var info = new TableSchemaInfo
        {
            Table = new TableInfo { Name = table, Database = targetDb, Schema = sch, Type = kind is "v" or "m" ? "view" : "table" },
            CreateSql = createSql,
        };
        QueryResult cols = await RunLockedCtxAsync(
            "SELECT a.attname, a.atttypid::regtype::text, a.attnotnull, pg_catalog.pg_get_expr(d.adbin, d.adrelid), c.relkind::text, a.attidentity::text, a.attgenerated::text, pg_catalog.coalesce(col_description(c.oid, a.attnum), ''), CASE WHEN a.atttypmod > 0 THEN a.atttypmod ELSE NULL END, pg_catalog.pg_get_expr(d.adbin, d.adrelid) LIKE 'nextval(%' , t.typname::text, a.attndims, a.attnum, t.typtype::text FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid = a.attrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace JOIN pg_catalog.pg_type t ON t.oid = a.atttypid LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum WHERE n.nspname = @schema AND c.relname = @table AND a.attnum > 0 AND NOT a.attisdropped ORDER BY a.attnum",
            null, cancellationToken, ("@schema", sch), ("@table", table)).ConfigureAwait(false);
        var pkColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexes = new Dictionary<string, IndexInfo>(StringComparer.OrdinalIgnoreCase);
        var indexOrder = new List<string>();
        QueryResult stats = await RunLockedCtxAsync(
            "SELECT ic.relname, ix.indisunique, ix.indisprimary, am.amname, a.attname, k.ord FROM pg_catalog.pg_index ix JOIN pg_catalog.pg_class ic ON ic.oid = ix.indexrelid JOIN pg_catalog.pg_class tc ON tc.oid = ix.indrelid JOIN pg_catalog.pg_namespace n ON n.oid = tc.relnamespace JOIN pg_catalog.pg_am am ON am.oid = ic.relam LEFT JOIN LATERAL unnest(ix.indkey) WITH ORDINALITY AS k(attnum, ord) ON true LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = tc.oid AND a.attnum = k.attnum WHERE n.nspname = @schema AND tc.relname = @table ORDER BY ic.relname, k.ord",
            null, cancellationToken, ("@schema", sch), ("@table", table)).ConfigureAwait(false);
        foreach (List<string?> row in stats.Rows)
        {
            if (row.Count < 5 || row[0] is null) continue;
            string indexName = row[0]!;
            bool primary = row[2] == "t";
            string? columnName = row[4];
            if (primary && columnName is not null) pkColumns.Add(columnName);
            if (!indexes.TryGetValue(indexName, out IndexInfo? ix))
            {
                ix = new IndexInfo { Name = indexName, IsUnique = row[1] == "t", IsPrimary = primary, Type = row.Count > 3 ? row[3] : null };
                indexes[indexName] = ix;
                indexOrder.Add(indexName);
            }
            if (!string.IsNullOrEmpty(columnName)) ix.Columns.Add(columnName!);
        }
        foreach (IndexInfo ix in indexes.Values)
            if (ix.IsUnique && !ix.IsPrimary && ix.Columns.Count == 1) uniqueColumns.Add(ix.Columns[0]);

        foreach (List<string?> row in cols.Rows)
        {
            if (row.Count < 8 || row[0] is null) continue;
            string columnName = row[0]!;
            string dataType = row[1] ?? "";
            bool notNull = row[2] == "t";
            string? defaultValue = string.IsNullOrEmpty(row[3]) ? null : row[3];
            bool identity = !string.IsNullOrEmpty(row[5]);
            bool generated = !string.IsNullOrEmpty(row[6]);
            string comment = row[7] ?? "";
            int? typmod = TryInt(row.Count > 8 ? row[8] : null);
            bool isSequenceDefault = row.Count > 9 && row[9] == "t";
            string typname = row.Count > 10 ? row[10] ?? "" : "";
            int ndims = TryInt(row.Count > 11 ? row[11] : null) ?? 0;
            bool isPrimaryKey = pkColumns.Contains(columnName);
            bool serial = isSequenceDefault || (isPrimaryKey && typname is "int4" or "int8" or "int2" && defaultValue is not null && defaultValue.StartsWith("nextval(", StringComparison.OrdinalIgnoreCase));
            (int? length, int? precision, int? scale) = ParseTypmod(dataType, typmod);
            string displayType = ndims > 0 || dataType.EndsWith("[]", StringComparison.Ordinal) ? dataType : dataType;
            info.Columns.Add(new ColumnInfo
            {
                Name = columnName,
                Type = SqliteSession.NormalizeDeclaredType(displayType),
                Nullable = !notNull && !isPrimaryKey,
                DefaultValue = serial ? null : defaultValue,
                IsPrimaryKey = isPrimaryKey,
                IsUnique = uniqueColumns.Contains(columnName),
                IsAutoIncrement = serial || identity,
                MaxLength = length,
                NumericPrecision = precision,
                NumericScale = scale,
                Comment = string.IsNullOrEmpty(comment) ? null : comment,
                OrdinalPosition = info.Columns.Count + 1,
            });
            _ = generated;
        }
        foreach (string name in indexOrder) info.Indexes.Add(indexes[name]);
        try
        {
            QueryResult fks = await RunLockedCtxAsync(
                "SELECT con.conname, a.attname, rc.relname, rn.nspname, ra.attname, CASE con.confupdtype WHEN 'a' THEN 'NO ACTION' WHEN 'r' THEN 'RESTRICT' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'd' THEN 'SET DEFAULT' END, CASE con.confdeltype WHEN 'a' THEN 'NO ACTION' WHEN 'r' THEN 'RESTRICT' WHEN 'c' THEN 'CASCADE' WHEN 'n' THEN 'SET NULL' WHEN 'd' THEN 'SET DEFAULT' END, k.ord FROM pg_catalog.pg_constraint con CROSS JOIN LATERAL unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord) LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum LEFT JOIN pg_catalog.pg_class rc ON rc.oid = con.confrelid LEFT JOIN pg_catalog.pg_namespace rn ON rn.oid = rc.relnamespace LEFT JOIN LATERAL (SELECT attname FROM pg_catalog.pg_attribute WHERE attrelid = con.confrelid AND attnum = con.confkey[k.ord]) ra(attname) ON true WHERE con.contype = 'f' AND con.conrelid = (SELECT c.oid FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relname = @table LIMIT 1) ORDER BY con.conname, k.ord",
                null, cancellationToken, ("@schema", sch), ("@table", table)).ConfigureAwait(false);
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
                        ReferencedTable = row[2] ?? "",
                        ReferencedSchema = row[3],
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

    private async Task<string> ResolveRelationKindAsync(string schema, string table, CancellationToken ct)
    {
        try
        {
            QueryResult r = await RunLockedCtxAsync(
                "SELECT c.relkind::text FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND c.relname = @table LIMIT 1",
                null, ct, ("@schema", schema), ("@table", table)).ConfigureAwait(false);
            return r.Rows.FirstOrDefault()?.FirstOrDefault() ?? "r";
        }
        catch { return "r"; }
    }

    /// <summary>
    /// 依据 PostgreSQL typmod 计算列长度/精度，对应 dbx 对 atttypmod 的解析：
    /// varchar(n) → typmod-4；numeric(p,s) → ((typmod-4)&gt;&gt;16, (typmod-4)&amp;65535)；bit(n) → typmod 等。
    /// </summary>
    internal static (int? length, int? precision, int? scale) ParseTypmod(string dataType, int? typmod)
    {
        if (typmod is null or < 0) return (null, null, null);
        string t = dataType.ToLowerInvariant();
        if (t is "character varying" or "varchar" or "character" or "char" or "bpchar" or "bit" or "varbit" or "bit varying")
            return (Math.Max(0, typmod.Value - 4), null, null);
        if (t is "numeric" or "decimal")
        {
            int m = typmod.Value - 4;
            int precision = (m >> 16) & 0xFFFF;
            int scale = m & 0xFFFF;
            if ((scale & 0x800) != 0) scale -= 0x1000;
            return (null, precision, scale);
        }
        if (t == "timestamp" || t == "timestamptz" || t == "time" || t == "timetz" || t == "interval")
            return (typmod.Value, null, null);
        return SqliteSession.ParseTypeLength(dataType);
    }

    private static (int? length, int? precision, int? scale) ParseColumnType(string dataType, int? maxLen, int? prec, int? scale)
    {
        (int? a, int? b, int? c) = SqliteSession.ParseTypeLength(dataType);
        return (maxLen ?? a, prec ?? b, scale ?? c);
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
        sb.Append("SELECT * FROM ").Append(ResolveTableRef(schema, table));
        if (!string.IsNullOrWhiteSpace(where)) sb.Append(" WHERE ").Append(where);
        if (!string.IsNullOrWhiteSpace(orderBy)) sb.Append(" ORDER BY ").Append(orderBy);
        sb.Append(" LIMIT ").Append(Math.Max(0, limit)).Append(" OFFSET ").Append(Math.Max(0, offset));
        return await ExecuteQueryAsync(sb.ToString(), new QueryExecutionOptions { PageSize = limit, MaxRows = limit, Database = db }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> CountTableRowsAsync(string? database, string? schema, string table, string? where, CancellationToken cancellationToken = default)
    {
        string sql = "SELECT COUNT(*) FROM " + ResolveTableRef(schema, table) + (string.IsNullOrWhiteSpace(where) ? "" : " WHERE " + where);
        QueryResult r = await RunLockedCtxAsync(sql, null, cancellationToken).ConfigureAwait(false);
        return long.TryParse(r.Rows.FirstOrDefault()?.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long c) ? c : 0;
    }

    public Task<long> UpdateCellAsync(string? database, string? schema, string table, string column, string? newValue, IReadOnlyDictionary<string, string?> keyColumns, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("PostgreSQL 驱动暂不支持数据编辑。");

    public Task<long> InsertRowAsync(string? database, string? schema, string table, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("PostgreSQL 驱动暂不支持数据编辑。");

    public Task<long> DeleteRowsAsync(string? database, string? schema, string table, IReadOnlyList<IReadOnlyDictionary<string, string?>> keys, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("PostgreSQL 驱动暂不支持数据编辑。");

    public async Task ExecuteDdlAsync(string sql, CancellationToken cancellationToken = default)
    {
        await ExecuteQueryAsync(sql, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetObjectSourceAsync(string? database, string? schema, string name, string kind, CancellationToken cancellationToken = default)
    {
        return await TryGetObjectSourceAsync(ResolveSchema(schema), name, kind, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> TryGetObjectSourceAsync(string schema, string name, string kind, CancellationToken cancellationToken)
    {
        string k = (string.IsNullOrWhiteSpace(kind) ? "table" : kind).ToLowerInvariant();
        string qualified = QuoteIdent(schema) + "." + QuoteIdent(name);
        try
        {
            string sql = k switch
            {
                "view" => "SELECT 'CREATE VIEW ' || pg_catalog.quote_ident(schemaname) || '.' || pg_catalog.quote_ident(viewname) || ' AS ' || definition || ';' AS src FROM pg_catalog.pg_views WHERE schemaname = @schema AND viewname = @name",
                "matview" => "SELECT 'CREATE MATERIALIZED VIEW ' || pg_catalog.quote_ident(schemaname) || '.' || pg_catalog.quote_ident(matviewname) || ' AS ' || definition || ';' AS src FROM pg_catalog.pg_matviews WHERE schemaname = @schema AND matviewname = @name",
                "function" => "SELECT pg_catalog.pg_get_functiondef(p.oid) FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = @schema AND p.proname = @name ORDER BY p.oid LIMIT 1",
                "procedure" => "SELECT pg_catalog.pg_get_functiondef(p.oid) FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = @schema AND p.proname = @name AND p.prokind = 'p' ORDER BY p.oid LIMIT 1",
                "trigger" => "SELECT pg_catalog.pg_get_triggerdef(t.oid) FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class c ON c.oid = t.tgrelid JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = @schema AND t.tgname = @name LIMIT 1",
                _ => "SELECT 'CREATE TABLE ' || pg_catalog.quote_ident(n.nspname) || '.' || pg_catalog.quote_ident(c.relname) || ' (\\n' || string_agg('  ' || pg_catalog.quote_ident(a.attname) || ' ' || pg_catalog.format_type(a.atttypid, a.atttypmod) || CASE WHEN a.attnotnull THEN ' NOT NULL' ELSE '' END || COALESCE(' DEFAULT ' || pg_catalog.pg_get_expr(d.adbin, d.adrelid), ''), ',\\n' ORDER BY a.attnum) || '\\n);' FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace JOIN pg_catalog.pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum WHERE n.nspname = @schema AND c.relname = @name GROUP BY n.nspname, c.relname",
            };
            QueryResult r = await RunLockedCtxAsync(sql, null, cancellationToken, ("@schema", schema), ("@name", name)).ConfigureAwait(false);
            if (r.Rows.Count == 0 || r.Rows[0].Count == 0) return null;
            _ = qualified;
            return r.Rows[0][0];
        }
        catch
        {
            return null;
        }
    }

    public async Task<QueryResult> ExplainAsync(string sql, CancellationToken cancellationToken = default)
    {
        string trimmed = StripLeadingComments(sql).Trim().TrimEnd(';');
        string planSql = trimmed.StartsWith("explain", StringComparison.OrdinalIgnoreCase) ? trimmed : "EXPLAIN " + trimmed;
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
