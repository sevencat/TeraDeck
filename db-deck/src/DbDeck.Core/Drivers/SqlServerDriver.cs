using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using DbDeck.Core.Models;
using Microsoft.Data.SqlClient;

namespace DbDeck.Core.Drivers;

/// <summary>SQL Server 驱动（对应 dbx <c>dbx-driver-sqlserver</c>），基于 Microsoft.Data.SqlClient。</summary>
public sealed class SqlServerDriver : IDatabaseDriver
{
    public const int DefaultPort = 1433;

    public string DbType => "sqlserver";

    public string Name => "SQL Server";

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
            return new ConnectionTestResult { Success = false, Message = SqlServerSession.FormatErrorForTest(ex), LatencyMs = sw.Elapsed.TotalMilliseconds };
        }
    }

    public static ConnectionEndpoint BuildEndpoint(ConnectionConfig config)
    {
        string host = string.IsNullOrWhiteSpace(config.Host) ? "127.0.0.1" : config.Host.Trim();
        return new ConnectionEndpoint { Host = host, Port = config.Port > 0 ? config.Port : DefaultPort };
    }

    public static SqlConnectionStringBuilder BuildConnectionString(ConnectionConfig config, ConnectionEndpoint endpoint)
    {
        ConnectionEndpoint ep = string.IsNullOrWhiteSpace(endpoint.Host) ? BuildEndpoint(config) : endpoint;
        string host = string.IsNullOrWhiteSpace(ep.Host) ? "127.0.0.1" : ep.Host;
        int port = ep.Port > 0 ? ep.Port : (config.Port > 0 ? config.Port : DefaultPort);
        bool namedInstance = host.Contains('\\', StringComparison.Ordinal);
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = namedInstance && !host.Contains(',', StringComparison.Ordinal) ? host : $"{host},{port}",
            InitialCatalog = string.IsNullOrWhiteSpace(config.Database) ? "master" : config.Database.Trim(),
            UserID = config.Username ?? string.Empty,
            Password = config.Password ?? string.Empty,
            ConnectTimeout = Math.Max(1, config.ConnectTimeoutSecs > 0 ? config.ConnectTimeoutSecs : 15),
            Pooling = false,
            TrustServerCertificate = true,
            MultipleActiveResultSets = false,
            ApplicationName = "DbDeck",
        };
        if (string.IsNullOrWhiteSpace(config.Username))
        {
            csb.IntegratedSecurity = true;
            csb.Authentication = SqlAuthenticationMethod.NotSpecified;
        }
        DbDeck.Core.Models.SslMode sslMode = config.Ssl?.Mode ?? DbDeck.Core.Models.SslMode.Prefer;
        csb.Encrypt = sslMode switch
        {
            DbDeck.Core.Models.SslMode.Disable => SqlConnectionEncryptOption.Optional,
            DbDeck.Core.Models.SslMode.Prefer => SqlConnectionEncryptOption.Optional,
            _ => SqlConnectionEncryptOption.Mandatory,
        };
        csb.TrustServerCertificate = sslMode is DbDeck.Core.Models.SslMode.Disable or DbDeck.Core.Models.SslMode.Prefer;
        if (config.Options.TryGetValue("encrypt", out string? enc) && bool.TryParse(enc, out bool encValue))
            csb.Encrypt = encValue ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional;
        if (config.Options.TryGetValue("trust_server_certificate", out string? tsc) && bool.TryParse(tsc, out bool tscValue))
            csb.TrustServerCertificate = tscValue;
        if (config.Options.TryGetValue("application_intent", out string? ai) && !string.IsNullOrWhiteSpace(ai))
            csb.ApplicationIntent = string.Equals(ai, "ReadOnly", StringComparison.OrdinalIgnoreCase) ? ApplicationIntent.ReadOnly : ApplicationIntent.ReadWrite;
        if (config.Options.TryGetValue("packet_size", out string? ps) && int.TryParse(ps, NumberStyles.Integer, CultureInfo.InvariantCulture, out int psv) && psv > 0)
            csb.PacketSize = psv;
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
                    case "encrypt":
                        csb.Encrypt = val.Equals("true", StringComparison.OrdinalIgnoreCase) || val.Equals("yes", StringComparison.OrdinalIgnoreCase) || val.Equals("mandatory", StringComparison.OrdinalIgnoreCase) || val == "1" ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional;
                        break;
                    case "trustservercertificate":
                    case "trust_server_certificate":
                        if (bool.TryParse(val, out bool tv)) csb.TrustServerCertificate = tv;
                        break;
                    case "applicationintent":
                    case "application_intent":
                        csb.ApplicationIntent = val.StartsWith("read", StringComparison.OrdinalIgnoreCase) ? ApplicationIntent.ReadOnly : ApplicationIntent.ReadWrite;
                        break;
                    case "application name":
                    case "application_name": csb.ApplicationName = val; break;
                    case "connect timeout":
                    case "connect_timeout":
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int urlTimeout) && urlTimeout > 0) csb.ConnectTimeout = urlTimeout;
                        break;
                }
            }
        }
        return csb;
    }

    public async Task<IDatabaseSession> ConnectAsync(ConnectionConfig config, ConnectionEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        SqlConnectionStringBuilder csb = BuildConnectionString(config, endpoint);
        var conn = new SqlConnection(csb.ConnectionString);
        try
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        string version = "SQL Server";
        try
        {
            version = "SQL Server " + conn.ServerVersion;
        }
        catch { }
        var session = new SqlServerSession(config, conn, version, csb.InitialCatalog ?? "");
        await session.ApplyInitialScriptAsync(config.InitScript, cancellationToken).ConfigureAwait(false);
        return session;
    }
}

/// <summary>SQL Server 会话：封装 Microsoft.Data.SqlClient 的异步 API。</summary>
public sealed class SqlServerSession : IDatabaseSession
{
    private readonly SqlConnection _conn;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _cancelLock = new();
    private SqlCommand? _activeCommand;
    private string _currentDatabase;
    private bool _disposed;

    public string ConnectionId { get; }
    public string ServerVersion { get; }
    public bool IsConnected => !_disposed && _conn.State == System.Data.ConnectionState.Open;
    public string CurrentDatabase => _currentDatabase;

    public SqlServerSession(ConnectionConfig config, SqlConnection conn, string version, string currentDatabase)
    {
        ConnectionId = config.Id;
        _conn = conn;
        ServerVersion = version;
        _currentDatabase = currentDatabase;
    }

    internal static string MapNativeTypeForTest(string nativeType) => MapTypeName(nativeType);

    internal static string? ConvertValueForTest(object? value, string mappedType) => ConvertValue(value, mappedType);

    internal static bool IsQueryForTest(string sql) => IsQuery(sql);

    internal static string QuoteIdentForTest(string ident) => QuoteIdent(ident);

    internal static bool HasTopLevelOrderByForTest(string sql) => HasTopLevelOrderBy(sql);

    internal static string BuildPagedQueryForTest(string sql, int limit, int offset) => BuildPagedQuery(sql, limit, offset);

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
        if (string.Equals(target, _currentDatabase, StringComparison.OrdinalIgnoreCase)) return;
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
        if (!string.IsNullOrWhiteSpace(options?.Database) && !string.Equals(options.Database!.Trim(), _currentDatabase, StringComparison.OrdinalIgnoreCase))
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
            || t.StartsWith("exec", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("execute", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("values", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("table", StringComparison.OrdinalIgnoreCase);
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
            if (s[i] == '-' && i + 1 < s.Length && s[i + 1] == '-')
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
        string u = (nativeType ?? "").Trim();
        int lt = u.IndexOf('<');
        if (lt > 0) u = u[..lt];
        int paren = u.IndexOf('(');
        if (paren > 0) u = u[..paren];
        int sp = u.IndexOf(' ');
        if (sp > 0) u = u[..sp];
        u = u.ToUpperInvariant();
        return u switch
        {
            "BIT" or "BOOL" or "BOOLEAN" => "BOOLEAN",
            "TINYINT" or "SMALLINT" or "INT" or "INTEGER" or "SMALLMONEY" or "YEAR" => "INTEGER",
            "BIGINT" => "BIGINT",
            "DECIMAL" or "NUMERIC" or "MONEY" => "DECIMAL",
            "FLOAT" or "REAL" => "DOUBLE",
            "DATE" => "DATE",
            "DATETIME" or "DATETIME2" or "SMALLDATETIME" or "DATETIMEOFFSET" or "DATETIME4" => "DATETIME",
            "TIME" => "TIME",
            "BINARY" or "VARBINARY" or "IMAGE" or "ROWVERSION" or "TIMESTAMP" or "GEOGRAPHY" or "GEOMETRY" or "HIERARCHYID" => "BLOB",
            "UNIQUEIDENTIFIER" or "GUID" => "UUID",
            "XML" or "SQL_VARIANT" => "TEXT",
            "CHAR" or "NCHAR" or "VARCHAR" or "NVARCHAR" or "TEXT" or "NTEXT" or "SYSNAME" or "STRING" or "SYSTEM.STRING" or "SYSTEM.GUID" or "SYSTEM.BYTE[]" or "BYTE[]" => "TEXT",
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
            case DateTimeOffset dto: return dto.ToString("yyyy-MM-dd HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture).Replace(".000000", "", StringComparison.Ordinal);
            case TimeSpan ts: return ts.ToString();
            case Guid g: return g.ToString();
            case SqlDecimal sd: return sd.ToString();
            case SqlMoney sm: return sm.Value.ToString(CultureInfo.InvariantCulture);
            case SqlDouble sdb: return sdb.Value.ToString("R", CultureInfo.InvariantCulture);
            case SqlSingle sf: return sf.Value.ToString("R", CultureInfo.InvariantCulture);
            case SqlDateTime sdt: return sdt.Value.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
            case IFormattable formattable: return formattable.ToString(null, CultureInfo.InvariantCulture);
            default: return value.ToString();
        }
    }

    /// <summary>把 SqlException 格式化为 dbx 风格（消息 + SQL Server 错误号）。</summary>
    internal static string FormatError(Exception ex)
    {
        if (ex is SqlException se)
        {
            if (se.Errors.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (SqlError err in se.Errors)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(err.Message);
                    sb.Append(" (error ").Append(err.Number.ToString(CultureInfo.InvariantCulture)).Append(')');
                }
                return sb.ToString();
            }
            return se.Message;
        }
        if (ex is InvalidOperationException ioe && ioe.InnerException is SqlException inner)
            return FormatError(inner);
        return ex.Message;
    }

    private string ResolveDb(string? database) =>
        string.IsNullOrWhiteSpace(database) ? CurrentDatabase : database!.Trim();

    private static string ResolveSchema(string? schema) =>
        string.IsNullOrWhiteSpace(schema) ? "dbo" : schema!.Trim();

    private static string QuoteIdent(string ident) => "[" + ident.Replace("]", "]]") + "]";

    private static string ResolveTableRef(string? database, string? schema, string table)
    {
        string s = ResolveSchema(schema);
        return QuoteIdent(s) + "." + QuoteIdent(table);
    }

    internal static bool HasTopLevelOrderBy(string sql)
    {
        string t = StripStringsAndComments(sql ?? "");
        int depth = 0;
        for (int i = 0; i < t.Length; i++)
        {
            char c = t[i];
            if (c == '(') depth++;
            else if (c == ')') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && c is 'O' or 'o' && MatchesWord(t, i, "ORDER"))
            {
                int j = SkipWs(t, i + 5);
                if (j >= 0 && MatchesWord(t, j, "BY")) return true;
            }
        }
        return false;
    }

    private static string StripStringsAndComments(string sql)
    {
        var sb = new StringBuilder(sql.Length);
        int i = 0;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c == '\'')
            {
                sb.Append(' ');
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == '\'' && i + 1 < sql.Length && sql[i + 1] == '\'') { i += 2; continue; }
                    if (sql[i] == '\'') { i++; break; }
                    i++;
                }
                continue;
            }
            if (c == '[')
            {
                sb.Append(' ');
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == ']' && i + 1 < sql.Length && sql[i + 1] == ']') { i += 2; continue; }
                    if (sql[i] == ']') { i++; break; }
                    i++;
                }
                continue;
            }
            if (c == '"')
            {
                sb.Append(' ');
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == '"' && i + 1 < sql.Length && sql[i + 1] == '"') { i += 2; continue; }
                    if (sql[i] == '"') { i++; break; }
                    i++;
                }
                continue;
            }
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                int nl = sql.IndexOf('\n', i);
                i = nl < 0 ? sql.Length : nl + 1;
                sb.Append(' ');
                continue;
            }
            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 2;
                sb.Append(' ');
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static bool MatchesWord(string s, int index, string word)
    {
        if (index < 0 || index + word.Length > s.Length) return false;
        if (string.Compare(s, index, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
        bool leftOk = index == 0 || !(char.IsLetterOrDigit(s[index - 1]) || s[index - 1] == '_');
        int end = index + word.Length;
        bool rightOk = end >= s.Length || !(char.IsLetterOrDigit(s[end]) || s[end] == '_');
        return leftOk && rightOk;
    }

    private static int SkipWs(string s, int index)
    {
        int i = index;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i < s.Length ? i : -1;
    }

    /// <summary>SQL Server 2012+ 的 OFFSET / FETCH 分页；缺少顶层 ORDER BY 时补 <c>ORDER BY (SELECT NULL)</c>（与 dbx 一致）。</summary>
    internal static string BuildPagedQuery(string sql, int limit, int offset)
    {
        string trimmed = (sql ?? "").Trim().TrimEnd(';');
        string pagination = $" OFFSET {Math.Max(0, offset)} ROWS FETCH NEXT {Math.Max(1, limit)} ROWS ONLY";
        if (HasTopLevelOrderBy(trimmed) && !HasTopLevelOffset(trimmed)) return trimmed + pagination;
        if (HasTopLevelOrderBy(trimmed) && HasTopLevelOffset(trimmed)) return trimmed;
        return trimmed + " ORDER BY (SELECT NULL)" + pagination;
    }

    private static bool HasTopLevelOffset(string sql)
    {
        string t = StripStringsAndComments(sql);
        int depth = 0;
        for (int i = 0; i < t.Length; i++)
        {
            if (t[i] == '(') depth++;
            else if (t[i] == ')') depth = Math.Max(0, depth - 1);
            else if (depth == 0 && MatchesWord(t, i, "OFFSET"))
            {
                int j = SkipWs(t, i + 6);
                if (j >= 0 && char.IsDigit(t[j])) return true;
            }
        }
        return false;
    }

    private Task<QueryResult> RunLockedCtxAsync(string sql, QueryExecutionOptions? options, CancellationToken cancellationToken) =>
        RunLockedCoreAsync(sql, options, cancellationToken, Array.Empty<(string, object?)>(), topLevel: true);

    private Task<QueryResult> RunLockedCtxAsync(string sql, QueryExecutionOptions? options, CancellationToken cancellationToken, params (string name, object? value)[] parameters) =>
        RunLockedCoreAsync(sql, options, cancellationToken, parameters, topLevel: false);

    private async Task<QueryResult> RunLockedCoreAsync(string sql, QueryExecutionOptions? options, CancellationToken cancellationToken, (string name, object? value)[] parameters, bool topLevel)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await ExecuteCoreImplAsync(sql, options, parameters, cancellationToken, topLevel).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async Task<QueryResult> ExecuteCoreImplAsync(string sql, QueryExecutionOptions? options, (string name, object? value)[] parameters, CancellationToken ct, bool topLevel)
    {
        bool query = IsQuery(sql);
        string effective = query ? sql : StripLeadingComments(sql);
        var sw = Stopwatch.StartNew();
        var result = new QueryResult { Statement = sql };
        await using SqlCommand cmd = _conn.CreateCommand();
        cmd.CommandText = effective;
        if (options?.TimeoutSecs > 0) cmd.CommandTimeout = options.TimeoutSecs;
        if (parameters.Length > 0)
        {
            cmd.CommandText = effective;
            foreach (var (name, value) in parameters)
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_cancelLock)
        {
            _activeCommand = cmd;
        }
        using CancellationTokenRegistration reg = ct.Register(static state => ((SqlCommand)state!).Cancel(), cmd);
        try
        {
            if (query)
            {
                await using SqlDataReader reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                do
                {
                    if (reader.FieldCount == 0) continue;
                    int startColumns = result.Columns.Count;
                    int fieldCount = reader.FieldCount;
                    for (int i = 0; i < fieldCount; i++)
                    {
                        string name = reader.GetName(i);
                        if (string.IsNullOrEmpty(name)) name = "column_" + (i + 1).ToString(CultureInfo.InvariantCulture);
                        string typeName = "";
                        try { typeName = reader.GetDataTypeName(i); } catch { }
                        result.Columns.Add(name);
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
                            raw.Add(v is INullable { IsNull: true } ? null : v);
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
            }
            else
            {
                int n = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                result.AffectedRows = Math.Max(0, n);
            }
        }
        finally
        {
            lock (_cancelLock)
            {
                if (ReferenceEquals(_activeCommand, cmd)) _activeCommand = null;
            }
        }
        result.ExecutionTimeMs = sw.Elapsed.TotalMilliseconds;
        return result;
    }

    private static bool IsSystemDatabase(string name) => name.ToLowerInvariant() switch
    {
        "master" or "model" or "msdb" or "tempdb" or "resource" or "distribution" => true,
        _ => false,
    };

    public async Task<List<DatabaseInfo>> ListDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<DatabaseInfo>();
        QueryResult r = await RunLockedCtxAsync(
            "SELECT d.name, d.collation_name, CAST(ep.value AS NVARCHAR(MAX)) FROM sys.databases d LEFT JOIN sys.extended_properties ep ON ep.class = 0 AND ep.name = N'MS_Description' AND ep.major_id = 0 AND ep.minor_id = DATABASEPROPERTYEX(d.name, 'DbId') ORDER BY d.name",
            null, cancellationToken).ConfigureAwait(false);
        foreach (List<string?> row in r.Rows)
        {
            if (row.Count == 0 || row[0] is null) continue;
            string name = row[0]!;
            list.Add(new DatabaseInfo
            {
                Name = name,
                Charset = row.Count > 1 ? row[1] : null,
                Comment = row.Count > 2 && !string.IsNullOrEmpty(row[2]) ? row[2] : null,
                IsSystem = IsSystemDatabase(name),
            });
        }
        return list;
    }

    public async Task<List<SchemaInfo>> ListSchemasAsync(string? database, CancellationToken cancellationToken = default)
    {
        var list = new List<SchemaInfo>();
        try
        {
            if (!string.IsNullOrWhiteSpace(database) && !string.Equals(database!.Trim(), _currentDatabase, StringComparison.OrdinalIgnoreCase))
                await UseDatabaseAsync(database!, cancellationToken).ConfigureAwait(false);
            QueryResult r = await RunLockedCtxAsync(
                "SELECT s.name, USER_NAME(s.principal_id) FROM sys.schemas s ORDER BY s.name",
                null, cancellationToken).ConfigureAwait(false);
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
        string? targetDb = !string.IsNullOrWhiteSpace(database) ? database!.Trim() : _currentDatabase;
        if (!string.IsNullOrWhiteSpace(database) && !string.Equals(targetDb, _currentDatabase, StringComparison.OrdinalIgnoreCase))
        {
            try { await UseDatabaseAsync(targetDb!, cancellationToken).ConfigureAwait(false); } catch { }
        }
        string sch = string.IsNullOrWhiteSpace(schema) ? "dbo" : schema!.Trim();
        try
        {
            QueryResult r = await RunLockedCtxAsync(
                "SELECT o.name, o.type_desc, CAST(ep.value AS NVARCHAR(MAX)), o.is_ms_shipped FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = o.object_id AND ep.minor_id = 0 AND ep.name = N'MS_Description' WHERE s.name = @schema AND o.type IN ('U', 'V', 'ET', 'S') AND o.is_ms_shipped = 0 ORDER BY CASE o.type WHEN 'U' THEN 0 WHEN 'V' THEN 1 ELSE 2 END, o.name",
                null, cancellationToken, ("@schema", sch)).ConfigureAwait(false);
            foreach (List<string?> row in r.Rows)
            {
                if (row.Count < 2 || row[0] is null) continue;
                string typeDesc = row[1] ?? "";
                string type = typeDesc.StartsWith("VIEW", StringComparison.OrdinalIgnoreCase) ? "view"
                    : typeDesc.StartsWith("EXTERNAL_TABLE", StringComparison.OrdinalIgnoreCase) ? "external table"
                    : typeDesc.StartsWith("SERVICE_QUEUE", StringComparison.OrdinalIgnoreCase) ? "queue" : "table";
                list.Add(new TableInfo
                {
                    Name = row[0]!,
                    Database = targetDb,
                    Schema = sch,
                    Type = type,
                    Engine = typeDesc,
                    Comment = row.Count > 2 && !string.IsNullOrEmpty(row[2]) ? row[2] : null,
                });
            }
        }
        catch { }
        return list;
    }

    public async Task<List<TreeItem>> ListTableObjectsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        var list = new List<TreeItem>();
        string sch = ResolveSchema(schema);
        string? db = !string.IsNullOrWhiteSpace(database) ? database!.Trim() : _currentDatabase;
        try
        {
            QueryResult cols = await RunLockedCtxAsync(
                "SELECT c.name, TYPE_NAME(c.user_type_id), c.is_nullable, CAST(ep.value AS NVARCHAR(MAX)), c.is_identity FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = o.schema_id LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = N'MS_Description' WHERE s.name = @schema AND o.name = @table ORDER BY c.column_id",
                null, cancellationToken, ("@schema", sch), ("@table", table)).ConfigureAwait(false);
            foreach (List<string?> row in cols.Rows)
            {
                if (row.Count < 3 || row[0] is null) continue;
                list.Add(new TreeItem
                {
                    Id = $"col:{table}:{row[0]}",
                    Label = row[0]!,
                    Kind = TreeNodeKind.Column,
                    Database = db,
                    Schema = sch,
                    ObjectName = table,
                    Comment = row.Count > 3 && !string.IsNullOrEmpty(row[3]) ? row[3] : null,
                    Meta = new() { ["type"] = row[1] ?? "", ["nullable"] = row[2] == "1" ? "1" : "0", ["identity"] = row.Count > 4 && row[4] == "1" ? "1" : "0" },
                });
            }
            QueryResult idx = await RunLockedCtxAsync(
                "SELECT i.name, i.is_unique, i.is_primary_key, i.type_desc FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE s.name = @schema AND o.name = @table AND i.type > 0 AND i.name IS NOT NULL ORDER BY i.index_id",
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
                    Meta = new() { ["unique"] = row[1] == "1" ? "1" : "0", ["primary"] = row[2] == "1" ? "1" : "0", ["type"] = row.Count > 3 ? row[3] ?? "" : "" },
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
        string? createSql = await GetObjectSourceAsync(targetDb, sch, table, "table", cancellationToken).ConfigureAwait(false);
        var info = new TableSchemaInfo
        {
            Table = new TableInfo { Name = table, Database = targetDb, Schema = sch, Type = "table" },
            CreateSql = createSql,
        };
        var pkColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uniqueColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexes = new Dictionary<string, IndexInfo>(StringComparer.OrdinalIgnoreCase);
        var indexOrder = new List<string>();
        QueryResult stats = await RunLockedCtxAsync(
            "SELECT i.name, i.is_unique, i.is_primary_key, i.type_desc, c.name, ic.key_ordinal FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id JOIN sys.schemas s ON s.schema_id = o.schema_id JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0 JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE s.name = @schema AND o.name = @table AND i.type > 0 AND i.name IS NOT NULL ORDER BY i.index_id, ic.key_ordinal",
            null, cancellationToken, ("@schema", sch), ("@table", table)).ConfigureAwait(false);
        foreach (List<string?> row in stats.Rows)
        {
            if (row.Count < 5 || row[0] is null) continue;
            string indexName = row[0]!;
            bool primary = row[2] == "1";
            string? columnName = row[4];
            if (primary && columnName is not null) pkColumns.Add(columnName);
            if (!indexes.TryGetValue(indexName, out IndexInfo? ix))
            {
                ix = new IndexInfo { Name = indexName, IsUnique = row[1] == "1", IsPrimary = primary, Type = row.Count > 3 ? row[3] : null };
                indexes[indexName] = ix;
                indexOrder.Add(indexName);
            }
            if (!string.IsNullOrEmpty(columnName)) ix.Columns.Add(columnName!);
        }
        foreach (IndexInfo ix in indexes.Values)
            if (ix.IsUnique && !ix.IsPrimary && ix.Columns.Count == 1) uniqueColumns.Add(ix.Columns[0]);

        QueryResult cols = await RunLockedCtxAsync(
            "SELECT c.name, TYPE_NAME(c.user_type_id), c.is_nullable, dc.definition, c.is_identity, c.max_length, c.precision, c.scale, CAST(ep.value AS NVARCHAR(MAX)), c.collation_name, c.column_id FROM sys.columns c JOIN sys.objects o ON o.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = o.schema_id LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id LEFT JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = N'MS_Description' WHERE s.name = @schema AND o.name = @table ORDER BY c.column_id",
            null, cancellationToken, ("@schema", sch), ("@table", table)).ConfigureAwait(false);
        foreach (List<string?> row in cols.Rows)
        {
            if (row.Count < 8 || row[0] is null) continue;
            string columnName = row[0]!;
            string dataType = row[1] ?? "";
            bool nullable = row[2] == "1";
            string? defaultValue = string.IsNullOrEmpty(row[3]) ? null : row[3];
            bool identity = row[4] == "1";
            int? maxLength = TryInt(row[5]);
            int? precision = TryInt(row[6]);
            int? scale = row[7] is null or "0" ? null : TryInt(row[7]);
            precision = precision is > 0 ? precision : null;
            bool isPrimaryKey = pkColumns.Contains(columnName);
            (int? length, int? pr, int? sc) = ParseSqlServerColumn(dataType, maxLength, precision, scale);
            info.Columns.Add(new ColumnInfo
            {
                Name = columnName,
                Type = SqliteSession.NormalizeDeclaredType(dataType),
                Nullable = nullable && !isPrimaryKey,
                DefaultValue = defaultValue,
                IsPrimaryKey = isPrimaryKey,
                IsUnique = uniqueColumns.Contains(columnName),
                IsAutoIncrement = identity,
                MaxLength = length,
                NumericPrecision = pr,
                NumericScale = sc,
                Charset = row.Count > 9 && !string.IsNullOrEmpty(row[9]) ? row[9] : null,
                Comment = row.Count > 8 && !string.IsNullOrEmpty(row[8]) ? row[8] : null,
                OrdinalPosition = info.Columns.Count + 1,
            });
        }
        foreach (string name in indexOrder) info.Indexes.Add(indexes[name]);
        try
        {
            QueryResult fks = await RunLockedCtxAsync(
                "SELECT fk.name, pc.name, rc.name, rs.name, rc2.name, fk.update_referential_action_desc, fk.delete_referential_action_desc, fkc.constraint_column_id FROM sys.foreign_keys fk JOIN sys.objects o ON o.object_id = fk.parent_object_id JOIN sys.schemas s ON s.schema_id = o.schema_id JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id JOIN sys.objects rc ON rc.object_id = fk.referenced_object_id JOIN sys.schemas rs ON rs.schema_id = rc.schema_id JOIN sys.columns rc2 ON rc2.object_id = fkc.referenced_object_id AND rc2.column_id = fkc.referenced_column_id WHERE s.name = @schema AND o.name = @table ORDER BY fk.name, fkc.constraint_column_id",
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
                        OnUpdate = NormalizeFkAction(row[5]),
                        OnDelete = NormalizeFkAction(row[6]),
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

    private static string? NormalizeFkAction(string? desc) => (desc ?? "").ToUpperInvariant() switch
    {
        "NO_ACTION" => "NO ACTION",
        "CASCADE" => "CASCADE",
        "SET_NULL" => "SET NULL",
        "SET_DEFAULT" => "SET DEFAULT",
        "" => null,
        string other => other.Replace('_', ' '),
    };

    /// <summary>按 dbx 规则解析 SQL Server 列长度/精度：n*char 的 max_length 为字节数需除以 2，-1 表示 max。</summary>
    internal static (int? length, int? precision, int? scale) ParseSqlServerColumn(string dataType, int? maxLength, int? precision, int? scale)
    {
        int? len = null;
        string t = (dataType ?? "").ToUpperInvariant();
        if (maxLength is int ml && ml > 0)
        {
            len = t is "NCHAR" or "NVARCHAR" ? ml / 2 : ml;
        }
        else if (maxLength == -1)
        {
            len = null;
        }
        int? pr = precision is > 0 ? precision : null;
        int? sc = scale is > 0 ? scale : null;
        if (t == "DECIMAL" || t == "NUMERIC") return (null, pr, sc);
        if (t == "DATETIME2" || t == "DATETIMEOFFSET" || t == "TIME") return (sc, null, null);
        return (len, pr, sc);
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
        sb.Append("SELECT * FROM ").Append(ResolveTableRef(null, schema, table));
        if (!string.IsNullOrWhiteSpace(where)) sb.Append(" WHERE ").Append(where);
        if (!string.IsNullOrWhiteSpace(orderBy)) sb.Append(" ORDER BY ").Append(orderBy);
        string sql = BuildPagedQuery(sb.ToString(), limit, offset);
        return await ExecuteQueryAsync(sql, new QueryExecutionOptions { PageSize = limit, MaxRows = limit, Database = db }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> CountTableRowsAsync(string? database, string? schema, string table, string? where, CancellationToken cancellationToken = default)
    {
        string sql = "SELECT COUNT_BIG(*) FROM " + ResolveTableRef(null, schema, table) + (string.IsNullOrWhiteSpace(where) ? "" : " WHERE " + where);
        QueryResult r = await RunLockedCtxAsync(sql, null, cancellationToken).ConfigureAwait(false);
        return long.TryParse(r.Rows.FirstOrDefault()?.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long c) ? c : 0;
    }

    public Task<long> UpdateCellAsync(string? database, string? schema, string table, string column, string? newValue, IReadOnlyDictionary<string, string?> keyColumns, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("SQL Server 驱动暂不支持数据编辑。");

    public Task<long> InsertRowAsync(string? database, string? schema, string table, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("SQL Server 驱动暂不支持数据编辑。");

    public Task<long> DeleteRowsAsync(string? database, string? schema, string table, IReadOnlyList<IReadOnlyDictionary<string, string?>> keys, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("SQL Server 驱动暂不支持数据编辑。");

    public async Task ExecuteDdlAsync(string sql, CancellationToken cancellationToken = default)
    {
        await ExecuteQueryAsync(sql, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> GetObjectSourceAsync(string? database, string? schema, string name, string kind, CancellationToken cancellationToken = default)
    {
        string sch = ResolveSchema(schema);
        string k = (string.IsNullOrWhiteSpace(kind) ? "table" : kind).ToLowerInvariant();
        try
        {
            if (!string.IsNullOrWhiteSpace(database) && !string.Equals(database!.Trim(), _currentDatabase, StringComparison.OrdinalIgnoreCase))
                await UseDatabaseAsync(database!, cancellationToken).ConfigureAwait(false);
            string sql = k switch
            {
                "view" => "SELECT m.definition FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE s.name = @schema AND o.name = @name AND o.type = 'V'",
                "procedure" or "function" or "trigger" => "SELECT m.definition FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id JOIN sys.schemas s ON s.schema_id = o.schema_id WHERE s.name = @schema AND o.name = @name",
                _ => "SELECT 'CREATE TABLE ' + QUOTENAME(s.name) + '.' + QUOTENAME(o.name) + ' (' + CHAR(10) + STRING_AGG('  ' + QUOTENAME(c.name) + ' ' + TYPE_NAME(c.user_type_id) + CASE WHEN TYPE_NAME(c.user_type_id) IN ('varchar','nvarchar','char','nchar','varbinary','binary') THEN '(' + CASE WHEN c.max_length = -1 THEN 'max' WHEN TYPE_NAME(c.user_type_id) IN ('nvarchar','nchar') THEN CAST(c.max_length / 2 AS VARCHAR(10)) ELSE CAST(c.max_length AS VARCHAR(10)) END + ')' WHEN TYPE_NAME(c.user_type_id) IN ('decimal','numeric') THEN '(' + CAST(c.precision AS VARCHAR(10)) + ',' + CAST(c.scale AS VARCHAR(10)) + ')' ELSE '' END + CASE WHEN c.is_identity = 1 THEN ' IDENTITY(1,1)' ELSE '' END + CASE WHEN c.is_nullable = 0 THEN ' NOT NULL' ELSE ' NULL' END, ',' + CHAR(10)) WITHIN GROUP (ORDER BY c.column_id) + CHAR(10) + ') FROM sys.tables o JOIN sys.schemas s ON s.schema_id = o.schema_id JOIN sys.columns c ON c.object_id = o.object_id WHERE s.name = @schema AND o.name = @name GROUP BY s.name, o.name",
            };
            QueryResult r = await RunLockedCtxAsync(sql, null, cancellationToken, ("@schema", sch), ("@name", name)).ConfigureAwait(false);
            if (r.Rows.Count == 0 || r.Rows[0].Count == 0) return null;
            return r.Rows[0][0];
        }
        catch
        {
            return null;
        }
    }

    public async Task<QueryResult> ExplainAsync(string sql, CancellationToken cancellationToken = default)
    {
        // SQL Server 无 EXPLAIN 关键字：设置 SHOWPLAN_TEXT 后执行语句返回计划文本（仅 SELECT 类查询）。
        string trimmed = StripLeadingComments(sql).Trim();
        if (!IsQuery(trimmed)) throw new NotSupportedException("SQL Server 仅支持对查询语句显示执行计划。");
        await using SqlCommand on = _conn.CreateCommand();
        on.CommandText = "SET SHOWPLAN_TEXT ON";
        await using SqlCommand query = _conn.CreateCommand();
        query.CommandText = trimmed;
        await using SqlCommand off = _conn.CreateCommand();
        off.CommandText = "SET SHOWPLAN_TEXT OFF";
        try
        {
            await on.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return await ExecuteCoreImplAsync(trimmed, null, Array.Empty<(string, object?)>(), cancellationToken, topLevel: true).ConfigureAwait(false);
        }
        finally
        {
            try { await off.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
        }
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
