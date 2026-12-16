using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using DbDeck.Core.Models;

namespace DbDeck.Core.Drivers;

/// <summary>Redis 驱动（对应 dbx <c>dbx-driver-redis</c>），零依赖的纯 C# RESP2 客户端。</summary>
public sealed class RedisDriver : IDatabaseDriver
{
    public const int DefaultPort = 6379;

    public string DbType => "redis";

    public string Name => "Redis";

    private sealed class ProbeSession(string version, string connectionId) : IDatabaseSession
    {
        public string ConnectionId { get; } = connectionId;
        public string ServerVersion { get; } = version;
        public bool IsConnected => false;
        public string CurrentDatabase => "db0";
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public Task UseDatabaseAsync(string database, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<QueryResult> ExecuteQueryAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default) => Task.FromResult(new QueryResult());
        public Task<List<SqlStatementResult>> ExecuteMultiAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default) => Task.FromResult(new List<SqlStatementResult>());
        public Task<List<DatabaseInfo>> ListDatabasesAsync(CancellationToken cancellationToken = default) => Task.FromResult(new List<DatabaseInfo>());
        public Task<List<SchemaInfo>> ListSchemasAsync(string? database, CancellationToken cancellationToken = default) => Task.FromResult(new List<SchemaInfo>());
        public Task<List<TableInfo>> ListTablesAsync(string? database, string? schema, CancellationToken cancellationToken = default) => Task.FromResult(new List<TableInfo>());
        public Task<List<TreeItem>> ListTableObjectsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default) => Task.FromResult(new List<TreeItem>());
        public Task<TableSchemaInfo> GetTableSchemaAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default) => Task.FromResult(new TableSchemaInfo());
        public Task<List<ColumnInfo>> GetColumnsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default) => Task.FromResult(new List<ColumnInfo>());
        public Task<QueryResult> GetTableDataAsync(string? database, string? schema, string table, int limit, int offset, string? orderBy, string? where, CancellationToken cancellationToken = default) => Task.FromResult(new QueryResult());
        public Task<long> CountTableRowsAsync(string? database, string? schema, string table, string? where, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<long> UpdateCellAsync(string? database, string? schema, string table, string column, string? newValue, IReadOnlyDictionary<string, string?> keyColumns, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<long> InsertRowAsync(string? database, string? schema, string table, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<long> DeleteRowsAsync(string? database, string? schema, string table, IReadOnlyList<IReadOnlyDictionary<string, string?>> keys, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task ExecuteDdlAsync(string sql, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> GetObjectSourceAsync(string? database, string? schema, string name, string kind, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<QueryResult> ExplainAsync(string sql, CancellationToken cancellationToken = default) => Task.FromResult(new QueryResult());
        public Task<QueryResult?> FetchMoreAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromResult<QueryResult?>(null);
        public Task CloseQuerySessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(ConnectionConfig config, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            (_, string version) = await ConnectCoreAsync(config, BuildEndpoint(config), probeOnly: true, cancellationToken).ConfigureAwait(false);
            return new ConnectionTestResult { Success = true, Message = "连接成功", LatencyMs = sw.Elapsed.TotalMilliseconds, ServerVersion = version };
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

    public static int ParseDatabaseIndex(string? database)
    {
        string d = (database ?? "").Trim();
        if (d.Length == 0) return 0;
        if (int.TryParse(d, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) && idx >= 0) return idx;
        throw new InvalidOperationException($"Redis 的数据库必须是大于等于 0 的整数编号：{database}");
    }

    public async Task<IDatabaseSession> ConnectAsync(ConnectionConfig config, ConnectionEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        (IDatabaseSession session, _) = await ConnectCoreAsync(config, endpoint, probeOnly: false, cancellationToken).ConfigureAwait(false);
        return session;
    }

    private async Task<(IDatabaseSession Session, string Version)> ConnectCoreAsync(ConnectionConfig config, ConnectionEndpoint endpoint, bool probeOnly, CancellationToken cancellationToken)
    {
        ConnectionEndpoint ep = string.IsNullOrWhiteSpace(endpoint.Host) ? BuildEndpoint(config) : endpoint;
        string host = string.IsNullOrWhiteSpace(ep.Host) ? "127.0.0.1" : ep.Host;
        int port = ep.Port > 0 ? ep.Port : (config.Port > 0 ? config.Port : DefaultPort);
        int timeoutMs = (int)Math.Clamp((config.ConnectTimeoutSecs > 0 ? config.ConnectTimeoutSecs : 15) * 1000L, 1000, int.MaxValue);
        int dbIndex = ParseDatabaseIndex(config.Database);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);
        var client = new RedisConnection(new TcpClient { NoDelay = true }, host, port);
        try
        {
            await client.OpenAsync(host, port, timeoutMs, timeoutCts.Token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(config.Password))
            {
                // Redis 6+ 支持 ACL 用户名；未填用户名时使用传统 AUTH password。
                RedisValue authReply = string.IsNullOrEmpty(config.Username)
                    ? await client.ExecuteAsync(timeoutCts.Token, "AUTH", config.Password).ConfigureAwait(false)
                    : await client.ExecuteAsync(timeoutCts.Token, "AUTH", config.Username, config.Password).ConfigureAwait(false);
                if (authReply is RedisError err) throw new InvalidOperationException("Redis 认证失败：" + err.Message);
            }
            string version = "Redis";
            if (probeOnly)
            {
                // 探测阶段只验证连通性与认证；需要认证而无密码的实例在 PING 时报 NOAUTH。
                RedisValue ping = await client.ExecuteAsync(timeoutCts.Token, "PING").ConfigureAwait(false);
                if (ping is RedisError perr)
                {
                    string pmsg = perr.Message.Contains("NOAUTH", StringComparison.OrdinalIgnoreCase) ? "Redis 认证失败：" + perr.Message : "Redis 连接失败：" + perr.Message;
                    throw new InvalidOperationException(pmsg);
                }
                try
                {
                    RedisValue pinfo = await client.ExecuteAsync(timeoutCts.Token, "INFO", "server").ConfigureAwait(false);
                    if (pinfo is RedisBulk { IsNil: false } pb)
                        foreach (string line in pb.Text.Split('\n'))
                            if (line.StartsWith("redis_version:", StringComparison.OrdinalIgnoreCase))
                            {
                                version = "Redis " + line["redis_version:".Length..].Trim();
                                break;
                            }
                }
                catch { }
                await client.DisposeAsync().ConfigureAwait(false);
                return (new ProbeSession(version, config.Id), version);
            }
            if (dbIndex > 0)
            {
                RedisValue selectReply = await client.ExecuteAsync(timeoutCts.Token, "SELECT", dbIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                if (selectReply is RedisError serr)
                {
                    string msg = serr.Message.Contains("NOAUTH", StringComparison.OrdinalIgnoreCase) ? "Redis 认证失败：" + serr.Message : "Redis 选择数据库失败：" + serr.Message;
                    throw new InvalidOperationException(msg);
                }
            }
            try
            {
                RedisValue info = await client.ExecuteAsync(timeoutCts.Token, "INFO", "server").ConfigureAwait(false);
                string text = info switch
                {
                    RedisBulk { IsNil: false } bulk => bulk.Text,
                    RedisSimple simple => simple.Text,
                    _ => "",
                };
                foreach (string line in text.Split('\n'))
                {
                    if (line.StartsWith("redis_version:", StringComparison.OrdinalIgnoreCase))
                    {
                        version = "Redis " + line["redis_version:".Length..].Trim();
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }
            var session = new RedisSession(config, client, version, dbIndex);
            await session.ApplyInitialScriptAsync(config.InitScript, timeoutCts.Token).ConfigureAwait(false);
            return (session, version);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

/// <summary>RESP2 值。</summary>
internal abstract class RedisValue
{
}

internal sealed class RedisSimple(string text) : RedisValue
{
    public string Text { get; } = text;
}

internal sealed class RedisError(string message) : RedisValue
{
    public string Message { get; } = message;
}

internal sealed class RedisInteger(long value) : RedisValue
{
    public long Value { get; } = value;
}

internal sealed class RedisBulk(string text, bool isNil) : RedisValue
{
    public string Text { get; } = text;

    public bool IsNil { get; } = isNil;
}

internal sealed class RedisArray(List<RedisValue> items) : RedisValue
{
    public List<RedisValue> Items { get; } = items;
}

/// <summary>同步锁定的 Redis 连接（单连接串行请求/响应）。</summary>
internal sealed class RedisConnection : IAsyncDisposable

{
    private readonly TcpClient _tcp;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _host;
    private readonly int _port;
    private Stream _stream = Stream.Null;
    private byte[] _buffer = new byte[8192];
    private int _start;
    private int _end;
    private bool _disposed;

    public RedisConnection(TcpClient tcp, string host, int port)
    {
        _tcp = tcp;
        _host = host;
        _port = port;
    }

    public bool IsConnected => !_disposed && _tcp.Connected;

    public async Task OpenAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        await _tcp.ConnectAsync(host, port, ct).ConfigureAwait(false);
        _stream = _tcp.GetStream();
    }

    public async Task<RedisValue> ExecuteAsync(CancellationToken ct, params string[] arguments)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            byte[] payload = EncodeCommand(arguments);
            await _stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
            return await ReadValueAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal static byte[] EncodeCommand(string[] arguments)
    {
        using var ms = new MemoryStream();
        WriteAscii(ms, "*" + arguments.Length.ToString(CultureInfo.InvariantCulture) + "\r\n");
        foreach (string arg in arguments)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(arg ?? "");
            WriteAscii(ms, "$" + bytes.Length.ToString(CultureInfo.InvariantCulture) + "\r\n");
            ms.Write(bytes, 0, bytes.Length);
            WriteAscii(ms, "\r\n");
        }
        return ms.ToArray();
    }

    private static void WriteAscii(Stream s, string text)
    {
        byte[] b = Encoding.ASCII.GetBytes(text);
        s.Write(b, 0, b.Length);
    }

    private async ValueTask<int> ReadByteAsync(CancellationToken ct)
    {
        byte[] b = await ReadExactAsync(1, ct).ConfigureAwait(false);
        return b[0];
    }

    private async ValueTask<byte[]> ReadExactAsync(int count, CancellationToken ct)
    {
        var result = new byte[count];
        int offset = 0;
        while (offset < count)
        {
            int available = _end - _start;
            if (available == 0)
            {
                _start = 0;
                _end = await _stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                if (_end == 0) throw new IOException("Redis 连接已关闭。");
                available = _end;
            }
            int take = Math.Min(available, count - offset);
            Buffer.BlockCopy(_buffer, _start, result, offset, take);
            _start += take;
            offset += take;
        }
        return result;
    }

    private async ValueTask<string> ReadLineAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        while (true)
        {
            int b = await ReadByteAsync(ct).ConfigureAwait(false);
            if (b == '\r')
            {
                int lf = await ReadByteAsync(ct).ConfigureAwait(false);
                if (lf == '\n') break;
                sb.Append('\r').Append((char)lf);
                continue;
            }
            sb.Append((char)b);
        }
        return sb.ToString();
    }

    private async ValueTask<RedisValue> ReadValueAsync(CancellationToken ct)
    {
        int prefix = await ReadByteAsync(ct).ConfigureAwait(false);
        switch (prefix)
        {
            case '+': return new RedisSimple(await ReadLineAsync(ct).ConfigureAwait(false));
            case '-': return new RedisError(await ReadLineAsync(ct).ConfigureAwait(false));
            case ':':
                string num = await ReadLineAsync(ct).ConfigureAwait(false);
                return long.TryParse(num, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? new RedisInteger(v) : new RedisInteger(0);
            case '$':
            {
                string lenText = await ReadLineAsync(ct).ConfigureAwait(false);
                if (!int.TryParse(lenText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int len)) throw new IOException("无效的 RESP 批量字符串长度：" + lenText);
                if (len < 0) return new RedisBulk("", true);
                byte[] data = await ReadExactAsync(len + 2, ct).ConfigureAwait(false);
                return new RedisBulk(Encoding.UTF8.GetString(data, 0, len), false);
            }
            case '*':
            {
                string lenText = await ReadLineAsync(ct).ConfigureAwait(false);
                if (!int.TryParse(lenText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int len)) throw new IOException("无效的 RESP 数组长度：" + lenText);
                if (len < 0) return new RedisArray(new List<RedisValue>());
                var items = new List<RedisValue>(len);
                for (int i = 0; i < len; i++)
                    items.Add(await ReadValueAsync(ct).ConfigureAwait(false));
                return new RedisArray(items);
            }
            default:
                throw new IOException($"无法识别的 RESP 前缀：{(char)prefix}（0x{prefix:X2}）");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await _stream.DisposeAsync().ConfigureAwait(false); } catch { }
        try { _tcp.Dispose(); } catch { }
        _gate.Dispose();
    }
}

/// <summary>Redis 会话：把 RESP 命令结果映射成通用的表格/对象树模型。</summary>
public sealed class RedisSession : IDatabaseSession
{
    private readonly RedisConnection _conn;
    private int _dbIndex;
    private bool _disposed;

    public string ConnectionId { get; }
    public string ServerVersion { get; }
    public bool IsConnected => !_disposed && _conn.IsConnected;
    public string CurrentDatabase => "db" + _dbIndex.ToString(CultureInfo.InvariantCulture);

    internal RedisSession(ConnectionConfig config, RedisConnection conn, string version, int dbIndex)
    {
        ConnectionId = config.Id;
        _conn = conn;
        ServerVersion = version;
        _dbIndex = dbIndex;
    }

    internal async Task ApplyInitialScriptAsync(string? script, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(script)) return;
        await ExecuteMultiAsync(script, null, ct).ConfigureAwait(false);
    }

    public async Task UseDatabaseAsync(string database, CancellationToken cancellationToken = default)
    {
        int index = RedisDriver.ParseDatabaseIndex(database);
        RedisValue reply = await _conn.ExecuteAsync(cancellationToken, "SELECT", index.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        if (reply is RedisError err) throw new InvalidOperationException("Redis 选择数据库失败：" + err.Message);
        _dbIndex = index;
    }

    public async Task<QueryResult> ExecuteQueryAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (options is { ReadOnly: true } && !IsReadOnlyCommand(FirstWord(sql)))
            throw new InvalidOperationException("当前会话为只读模式，仅允许执行读取命令。");
        if (!string.IsNullOrWhiteSpace(options?.Database) && !string.Equals(options.Database.Trim(), CurrentDatabase, StringComparison.OrdinalIgnoreCase))
            await UseDatabaseAsync(options.Database!, cancellationToken).ConfigureAwait(false);
        string[] args = SplitCommand(sql);
        if (args.Length == 0) throw new InvalidOperationException("命令不能为空。");
        var sw = Stopwatch.StartNew();
        RedisValue reply = await _conn.ExecuteAsync(cancellationToken, args).ConfigureAwait(false);
        if (reply is RedisError err) throw new InvalidOperationException("Redis 错误：" + err.Message);
        QueryResult result = ToQueryResult(args, reply, 0);
        if (string.Equals(args[0], "SELECT", StringComparison.OrdinalIgnoreCase) && args.Length > 1 && result.AffectedRows > 0)
            _dbIndex = RedisDriver.ParseDatabaseIndex(args[1]);
        sw.Stop();
        result.ExecutionTimeMs = sw.Elapsed.TotalMilliseconds;
        return result;
    }

    public async Task<List<SqlStatementResult>> ExecuteMultiAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default)
    {
        var results = new List<SqlStatementResult>();
        foreach (string stmt in SplitStatements(sql))
        {
            if (string.IsNullOrWhiteSpace(stmt)) continue;
            try
            {
                QueryResult r = await ExecuteQueryAsync(stmt, options, cancellationToken).ConfigureAwait(false);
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

    private static string FirstWord(string sql)
    {
        string[] args = SplitCommand(sql);
        return args.Length > 0 ? args[0] : "";
    }

    private static readonly HashSet<string> WriteCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "SET", "SETEX", "PSETEX", "SETNX", "MSET", "MSETNX", "APPEND", "GETSET", "GETDEL", "GETEX", "INCR", "INCRBY", "INCRBYFLOAT", "DECR", "DECRBY",
        "DEL", "UNLINK", "EXPIRE", "PEXPIRE", "EXPIREAT", "PEXPIREAT", "PERSIST", "RENAME", "RENAMENX", "MOVE", "COPY", "RESTORE", "TOUCH", "SORT",
        "HSET", "HMSET", "HSETNX", "HDEL", "HINCRBY", "HINCRBYFLOAT", "LPUSH", "LPUSHX", "RPUSH", "RPUSHX", "LPOP", "RPOP", "LSET", "LREM", "LTRIM", "LINSERT", "LMOVE", "RPOPLPUSH",
        "SADD", "SREM", "SPOP", "SMOVE", "ZADD", "ZREM", "ZINCRBY", "ZREMRANGEBYRANK", "ZREMRANGEBYSCORE", "ZREMRANGEBYLEX", "ZPOPMIN", "ZPOPMAX",
        "XADD", "XDEL", "XTRIM", "PFADD", "PFMERGE", "GEOADD", "SETBIT", "BITOP", "BITFIELD", "FLUSHDB", "FLUSHALL", "SWAPDB", "SELECT", "CONFIG", "ACL", "CLIENT", "DEBUG", "SHUTDOWN", "SCRIPT", "FUNCTION", "EVAL", "EVALSHA",
    };

    private static bool IsReadOnlyCommand(string command) => !WriteCommands.Contains(command);

    /// <summary>把一条 Redis 命令行按空白切分，支持双引号/单引号转义。</summary>
    internal static string[] SplitCommand(string commandLine)
    {
        var args = new List<string>();
        if (string.IsNullOrEmpty(commandLine)) return Array.Empty<string>();
        var sb = new StringBuilder();
        char quote = '\0';
        bool tokenStarted = false;
        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < commandLine.Length)
                {
                    char n = commandLine[++i];
                    sb.Append(n switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => n });
                    continue;
                }
                if (c == quote) { quote = '\0'; continue; }
                sb.Append(c);
                continue;
            }
            if (c is '"' or '\'')
            {
                quote = c;
                tokenStarted = true;
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                if (tokenStarted) { args.Add(sb.ToString()); sb.Clear(); tokenStarted = false; }
                continue;
            }
            tokenStarted = true;
            sb.Append(c);
        }
        if (tokenStarted) args.Add(sb.ToString());
        return args.ToArray();
    }

    /// <summary>按换行切分多条 Redis 命令（逐行一条）。</summary>
    private static List<string> SplitStatements(string script)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(script)) return list;
        foreach (string raw in script.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.EndsWith(';')) line = line[..^1].Trim();
            if (line.Length > 0) list.Add(line);
        }
        return list;
    }

    private static string Render(RedisValue v) => v switch
    {
        RedisSimple s => s.Text,
        RedisError e => e.Message,
        RedisInteger i => i.Value.ToString(CultureInfo.InvariantCulture),
        RedisBulk { IsNil: true } => "(nil)",
        RedisBulk b => b.Text,
        RedisArray a => "[" + string.Join(", ", a.Items.Select(Render)) + "]",
        _ => "",
    };

    private static string FirstArg(string[] args) => args.Length > 0 ? args[0].ToUpperInvariant() : "";

    private static bool IsWriteAck(string command, string text) =>
        text is "OK" or "QUEUED" || (command == "RESET" && text == "RESET");

    private static QueryResult ToQueryResult(string[] args, RedisValue reply, double elapsedMs)
    {
        var result = new QueryResult { Statement = string.Join(' ', args), ExecutionTimeMs = elapsedMs };
        switch (reply)
        {
            case RedisInteger i:
                result.AffectedRows = i.Value;
                return result;
            case RedisSimple s:
                if (IsWriteAck(FirstArg(args), s.Text))
                {
                    result.AffectedRows = 1;
                    result.Messages.Add(new QueryMessage { Level = "info", Text = s.Text });
                }
                result.Columns.Add("Result");
                result.ColumnTypes.Add("TEXT");
                result.ColumnSortables.Add(true);
                result.Rows.Add(new List<string?> { s.Text });
                result.RawRows.Add(new List<object?> { s.Text });
                return result;
            case RedisBulk b when b.IsNil:
                result.Columns.Add("Value");
                result.ColumnTypes.Add("TEXT");
                result.ColumnSortables.Add(true);
                result.Rows.Add(new List<string?> { null });
                result.RawRows.Add(new List<object?> { null });
                return result;
            case RedisBulk bulk:
                result.Columns.Add("Value");
                result.ColumnTypes.Add("TEXT");
                result.ColumnSortables.Add(true);
                result.Rows.Add(new List<string?> { bulk.Text });
                result.RawRows.Add(new List<object?> { bulk.Text });
                return result;
            case RedisArray arr:
            {
                string cmd = args.Length > 0 ? args[0].ToUpperInvariant() : "";
                if (string.Equals(cmd, "HGETALL", StringComparison.Ordinal))
                {
                    result.Columns.Add("Field");
                    result.Columns.Add("Value");
                    result.ColumnTypes.Add("TEXT");
                    result.ColumnTypes.Add("TEXT");
                    result.ColumnSortables.Add(true);
                    result.ColumnSortables.Add(true);
                    for (int i = 0; i + 1 < arr.Items.Count; i += 2)
                    {
                        string field = Render(arr.Items[i]);
                        string value = Render(arr.Items[i + 1]);
                        result.Rows.Add(new List<string?> { field, value });
                        result.RawRows.Add(new List<object?> { field, value });
                    }
                    return result;
                }
                if (string.Equals(cmd, "CONFIG", StringComparison.Ordinal) && string.Equals(args.Length > 1 ? args[1] : "", "GET", StringComparison.OrdinalIgnoreCase))
                {
                    result.Columns.Add("Parameter");
                    result.Columns.Add("Value");
                    result.ColumnTypes.Add("TEXT");
                    result.ColumnTypes.Add("TEXT");
                    result.ColumnSortables.Add(true);
                    result.ColumnSortables.Add(true);
                    for (int i = 0; i + 1 < arr.Items.Count; i += 2)
                    {
                        string k = Render(arr.Items[i]);
                        string v = Render(arr.Items[i + 1]);
                        result.Rows.Add(new List<string?> { k, v });
                        result.RawRows.Add(new List<object?> { k, v });
                    }
                    return result;
                }
                if (cmd is "ZRANGE" or "ZREVRANGE" or "ZRANGEBYSCORE" or "ZREVRANGEBYSCORE" && args.Length > 6 && args.Contains("WITHSCORES", StringComparer.OrdinalIgnoreCase))
                {
                    result.Columns.Add("Member");
                    result.Columns.Add("Score");
                    result.ColumnTypes.Add("TEXT");
                    result.ColumnTypes.Add("DOUBLE");
                    result.ColumnSortables.Add(true);
                    result.ColumnSortables.Add(true);
                    for (int i = 0; i + 1 < arr.Items.Count; i += 2)
                    {
                        string member = Render(arr.Items[i]);
                        string score = Render(arr.Items[i + 1]);
                        result.Rows.Add(new List<string?> { member, score });
                        result.RawRows.Add(new List<object?> { member, score });
                    }
                    return result;
                }
                if (arr.Items.Count > 0 && arr.Items[0] is RedisArray)
                {
                    // 如 SCAN / HSCAN / SSCAN / ZSCAN：首项是游标，第二项是元素数组。
                    bool pair = string.Equals(cmd, "HSCAN", StringComparison.OrdinalIgnoreCase) || string.Equals(cmd, "ZSCAN", StringComparison.OrdinalIgnoreCase);
                    if (pair)
                    {
                        result.Columns.Add("Field");
                        result.Columns.Add("Value");
                        result.ColumnTypes.Add("TEXT");
                        result.ColumnTypes.Add("TEXT");
                        result.ColumnSortables.Add(true);
                        result.ColumnSortables.Add(true);
                        if (arr.Items.Count > 1 && arr.Items[1] is RedisArray inner)
                        {
                            for (int i = 0; i + 1 < inner.Items.Count; i += 2)
                            {
                                string a = Render(inner.Items[i]);
                                string b = Render(inner.Items[i + 1]);
                                result.Rows.Add(new List<string?> { a, b });
                                result.RawRows.Add(new List<object?> { a, b });
                            }
                        }
                        return result;
                    }
                    result.Columns.Add("Item");
                    result.ColumnTypes.Add("TEXT");
                    result.ColumnSortables.Add(true);
                    if (arr.Items.Count > 1 && arr.Items[1] is RedisArray items)
                    {
                        foreach (RedisValue item in items.Items)
                        {
                            if (item is RedisArray nested)
                            {
                                string joined = string.Join(", ", nested.Items.Select(Render));
                                result.Rows.Add(new List<string?> { joined });
                                result.RawRows.Add(new List<object?> { joined });
                            }
                            else
                            {
                                string s = Render(item);
                                result.Rows.Add(new List<string?> { s });
                                result.RawRows.Add(new List<object?> { s });
                            }
                        }
                    }
                    return result;
                }
                result.Columns.Add("Item");
                result.ColumnTypes.Add("TEXT");
                result.ColumnSortables.Add(true);
                foreach (RedisValue item in arr.Items)
                {
                    string s = item is RedisBulk { IsNil: true } ? null! : Render(item);
                    result.Rows.Add(new List<string?> { s });
                    result.RawRows.Add(new List<object?> { s });
                }
                return result;
            }
            default:
                return result;
        }
    }

    public async Task<List<DatabaseInfo>> ListDatabasesAsync(CancellationToken cancellationToken = default)
    {
        var list = new List<DatabaseInfo>();
        RedisValue info = await _conn.ExecuteAsync(cancellationToken, "INFO", "keyspace").ConfigureAwait(false);
        string text = info is RedisBulk bulk ? bulk.Text : "";
        foreach (string line in text.Split('\n'))
        {
            string t = line.Trim();
            if (!t.StartsWith("db", StringComparison.OrdinalIgnoreCase) || !t.Contains(':')) continue;
            string name = t[..t.IndexOf(':')];
            list.Add(new DatabaseInfo { Name = name, Comment = t[(t.IndexOf(':') + 1)..] });
        }
        if (list.Count == 0)
        {
            for (int i = 0; i < 16; i++)
                list.Add(new DatabaseInfo { Name = "db" + i.ToString(CultureInfo.InvariantCulture) });
        }
        return list;
    }

    public Task<List<SchemaInfo>> ListSchemasAsync(string? database, CancellationToken cancellationToken = default) =>
        Task.FromResult(new List<SchemaInfo>());

    public async Task<List<TableInfo>> ListTablesAsync(string? database, string? schema, CancellationToken cancellationToken = default)
    {
        var list = new List<TableInfo>();
        await EnsureDatabaseAsync(database, cancellationToken).ConfigureAwait(false);
        string cursor = "0";
        do
        {
            RedisValue reply = await _conn.ExecuteAsync(cancellationToken, "SCAN", cursor, "COUNT", "500").ConfigureAwait(false);
            if (reply is RedisError err) throw new InvalidOperationException("Redis 错误：" + err.Message);
            if (reply is not RedisArray arr || arr.Items.Count < 2) break;
            cursor = arr.Items[0] is RedisBulk cb ? cb.Text : "0";
            if (arr.Items[1] is RedisArray keys)
            {
                foreach (RedisValue kv in keys.Items)
                {
                    if (kv is not RedisBulk { IsNil: false } kb || string.IsNullOrEmpty(kb.Text)) continue;
                    string key = kb.Text;
                    string type = "string";
                    try
                    {
                        RedisValue t = await _conn.ExecuteAsync(cancellationToken, "TYPE", key).ConfigureAwait(false);
                        if (t is RedisSimple ts) type = ts.Text;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                    list.Add(new TableInfo { Name = key, Database = CurrentDatabase, Type = type, Comment = type, Engine = "redis" });
                }
            }
        } while (cursor != "0");
        return list;
    }

    public async Task<List<TreeItem>> ListTableObjectsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        var list = new List<TreeItem>();
        try
        {
            string type = await KeyTypeAsync(table, cancellationToken).ConfigureAwait(false);
            foreach ((string field, string value) in await DescribeKeyAsync(table, type, 200, cancellationToken).ConfigureAwait(false))
            {
                list.Add(new TreeItem
                {
                    Id = $"key:{table}:{field}",
                    Label = field,
                    Kind = TreeNodeKind.Column,
                    ObjectName = table,
                    Database = CurrentDatabase,
                    HasChildren = false,
                    Meta = new() { ["type"] = type, ["value"] = value },
                });
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        return list;
    }

    public async Task<TableSchemaInfo> GetTableSchemaAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        string type = await KeyTypeAsync(table, cancellationToken).ConfigureAwait(false);
        var info = new TableSchemaInfo
        {
            Table = new TableInfo { Name = table, Database = CurrentDatabase, Type = type, Engine = "redis" },
        };
        string[] columnNames = type switch
        {
            "hash" => new[] { "Field", "Value" },
            "zset" => new[] { "Member", "Score" },
            "list" => new[] { "Index", "Value" },
            "set" => new[] { "Member" },
            "stream" => new[] { "Id", "Fields" },
            _ => new[] { "Value" },
        };
        foreach (string name in columnNames)
        {
            info.Columns.Add(new ColumnInfo { Name = name, Type = type == "zset" && name == "Score" ? "DOUBLE" : "TEXT", OrdinalPosition = info.Columns.Count + 1 });
        }
        return info;
    }

    public async Task<List<ColumnInfo>> GetColumnsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default)
    {
        TableSchemaInfo info = await GetTableSchemaAsync(database, schema, table, cancellationToken).ConfigureAwait(false);
        return info.Columns;
    }

    private async Task<string> KeyTypeAsync(string key, CancellationToken ct)
    {
        RedisValue t = await _conn.ExecuteAsync(ct, "TYPE", key).ConfigureAwait(false);
        return t is RedisSimple s ? s.Text : "none";
    }

    private async Task<List<(string Field, string Value)>> DescribeKeyAsync(string key, string type, int limit, CancellationToken ct)
    {
        var rows = new List<(string, string)>();
        int take = Math.Max(0, limit);
        switch (type)
        {
            case "string":
                rows.Add(("Value", Render(await _conn.ExecuteAsync(ct, "GET", key).ConfigureAwait(false))));
                break;
            case "hash":
                if (await _conn.ExecuteAsync(ct, "HGETALL", key).ConfigureAwait(false) is RedisArray hash)
                    for (int i = 0; i + 1 < hash.Items.Count && rows.Count < take; i += 2)
                        rows.Add((Render(hash.Items[i]), Render(hash.Items[i + 1])));
                break;
            case "list":
                if (await _conn.ExecuteAsync(ct, "LRANGE", key, "0", (take - 1).ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false) is RedisArray list)
                    for (int i = 0; i < list.Items.Count && i < take; i++)
                        rows.Add((i.ToString(CultureInfo.InvariantCulture), Render(list.Items[i])));
                break;
            case "set":
                if (await _conn.ExecuteAsync(ct, "SMEMBERS", key).ConfigureAwait(false) is RedisArray set)
                    for (int i = 0; i < set.Items.Count && rows.Count < take; i++)
                        rows.Add((Render(set.Items[i]), ""));
                break;
            case "zset":
                if (await _conn.ExecuteAsync(ct, "ZRANGE", key, "0", (take - 1).ToString(CultureInfo.InvariantCulture), "WITHSCORES").ConfigureAwait(false) is RedisArray zset)
                    for (int i = 0; i + 1 < zset.Items.Count && rows.Count < take; i += 2)
                        rows.Add((Render(zset.Items[i]), Render(zset.Items[i + 1])));
                break;
            case "stream":
                if (await _conn.ExecuteAsync(ct, "XRANGE", key, "-", "+", "COUNT", take.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false) is RedisArray stream)
                {
                    foreach (RedisValue entry in stream.Items)
                    {
                        if (rows.Count >= take) break;
                        if (entry is RedisArray pair && pair.Items.Count >= 2)
                        {
                            string id = Render(pair.Items[0]);
                            string fields = pair.Items[1] is RedisArray fa ? string.Join(", ", fa.Items.Select(Render)) : Render(pair.Items[1]);
                            rows.Add((id, fields));
                        }
                    }
                }
                break;
        }
        return rows;
    }

    private async Task EnsureDatabaseAsync(string? database, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(database)) return;
        // 接受 "3" 与 "db3" 两种写法；仅当编号与当前库不同才执行 SELECT。
        string trimmed = database.Trim();
        string normalized = int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ? "db" + trimmed : trimmed;
        if (!string.Equals(normalized, CurrentDatabase, StringComparison.OrdinalIgnoreCase))
            await UseDatabaseAsync(database!, cancellationToken).ConfigureAwait(false);
    }

    public async Task<QueryResult> GetTableDataAsync(string? database, string? schema, string table, int limit, int offset, string? orderBy, string? where, CancellationToken cancellationToken = default)
    {
        await EnsureDatabaseAsync(database, cancellationToken).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        string type = await KeyTypeAsync(table, cancellationToken).ConfigureAwait(false);
        if (type == "none")
        {
            sw.Stop();
            return new QueryResult { Columns = { "Value" }, ColumnTypes = { "TEXT" }, ColumnSortables = { true }, ExecutionTimeMs = sw.Elapsed.TotalMilliseconds, Statement = $"GET {table}" };
        }
        var result = new QueryResult { ExecutionTimeMs = 0, Statement = $"{type.ToUpperInvariant()} {table}" };
        int take = Math.Max(1, limit);
        switch (type)
        {
            case "string":
                result.Columns.Add("Value");
                result.ColumnTypes.Add("TEXT");
                result.ColumnSortables.Add(true);
                if (offset == 0)
                {
                    string value = Render(await _conn.ExecuteAsync(cancellationToken, "GET", table).ConfigureAwait(false));
                    result.Rows.Add(new List<string?> { value });
                    result.RawRows.Add(new List<object?> { value });
                }
                break;
            case "hash":
                result.Columns.Add("Field");
                result.Columns.Add("Value");
                result.ColumnTypes.Add("TEXT");
                result.ColumnTypes.Add("TEXT");
                result.ColumnSortables.Add(true);
                result.ColumnSortables.Add(true);
                if (await _conn.ExecuteAsync(cancellationToken, "HGETALL", table).ConfigureAwait(false) is RedisArray hash)
                {
                    var pairs = new List<(string, string)>();
                    for (int i = 0; i + 1 < hash.Items.Count; i += 2) pairs.Add((Render(hash.Items[i]), Render(hash.Items[i + 1])));
                    foreach ((string f, string v) in pairs.Skip(Math.Max(0, offset)).Take(take))
                    {
                        result.Rows.Add(new List<string?> { f, v });
                        result.RawRows.Add(new List<object?> { f, v });
                    }
                    result.Truncated = pairs.Count > offset + take;
                }
                break;
            case "list":
                result.Columns.Add("Index");
                result.Columns.Add("Value");
                result.ColumnTypes.Add("INTEGER");
                result.ColumnTypes.Add("TEXT");
                result.ColumnSortables.Add(true);
                result.ColumnSortables.Add(true);
                if (await _conn.ExecuteAsync(cancellationToken, "LRANGE", table, offset.ToString(CultureInfo.InvariantCulture), (offset + take - 1).ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false) is RedisArray list)
                {
                    for (int i = 0; i < list.Items.Count; i++)
                    {
                        string idx = (offset + i).ToString(CultureInfo.InvariantCulture);
                        string v = Render(list.Items[i]);
                        result.Rows.Add(new List<string?> { idx, v });
                        result.RawRows.Add(new List<object?> { offset + i, v });
                    }
                    RedisValue llen = await _conn.ExecuteAsync(cancellationToken, "LLEN", table).ConfigureAwait(false);
                    result.Truncated = llen is RedisInteger len && len.Value > offset + take;
                }
                break;
            case "set":
                result.Columns.Add("Member");
                result.ColumnTypes.Add("TEXT");
                result.ColumnSortables.Add(false);
                if (await _conn.ExecuteAsync(cancellationToken, "SMEMBERS", table).ConfigureAwait(false) is RedisArray set)
                {
                    var members = set.Items.Select(Render).ToList();
                    if (string.Equals(orderBy, "desc", StringComparison.OrdinalIgnoreCase)) members.Reverse();
                    else if (string.Equals(orderBy, "asc", StringComparison.OrdinalIgnoreCase)) members.Sort(StringComparer.Ordinal);
                    foreach (string m in members.Skip(Math.Max(0, offset)).Take(take))
                    {
                        result.Rows.Add(new List<string?> { m });
                        result.RawRows.Add(new List<object?> { m });
                    }
                    result.Truncated = members.Count > offset + take;
                }
                break;
            case "zset":
                result.Columns.Add("Member");
                result.Columns.Add("Score");
                result.ColumnTypes.Add("TEXT");
                result.ColumnTypes.Add("DOUBLE");
                result.ColumnSortables.Add(true);
                result.ColumnSortables.Add(true);
                if (await _conn.ExecuteAsync(cancellationToken, "ZRANGE", table, offset.ToString(CultureInfo.InvariantCulture), (offset + take - 1).ToString(CultureInfo.InvariantCulture), "WITHSCORES").ConfigureAwait(false) is RedisArray zset)
                {
                    for (int i = 0; i + 1 < zset.Items.Count; i += 2)
                    {
                        string member = Render(zset.Items[i]);
                        string score = Render(zset.Items[i + 1]);
                        result.Rows.Add(new List<string?> { member, score });
                        result.RawRows.Add(new List<object?> { member, score });
                    }
                    RedisValue zcard = await _conn.ExecuteAsync(cancellationToken, "ZCARD", table).ConfigureAwait(false);
                    result.Truncated = zcard is RedisInteger zc && zc.Value > offset + take;
                }
                break;
            case "stream":
                result.Columns.Add("Id");
                result.Columns.Add("Fields");
                result.ColumnTypes.Add("TEXT");
                result.ColumnTypes.Add("TEXT");
                result.ColumnSortables.Add(true);
                result.ColumnSortables.Add(true);
                if (await _conn.ExecuteAsync(cancellationToken, "XRANGE", table, "-", "+", "COUNT", (offset + take).ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false) is RedisArray stream)
                {
                    int skipped = 0;
                    foreach (RedisValue entry in stream.Items)
                    {
                        if (entry is not RedisArray pair || pair.Items.Count < 2) continue;
                        if (skipped++ < offset) continue;
                        string id = Render(pair.Items[0]);
                        string fields = pair.Items[1] is RedisArray fa ? string.Join(", ", fa.Items.Select(Render)) : Render(pair.Items[1]);
                        result.Rows.Add(new List<string?> { id, fields });
                        result.RawRows.Add(new List<object?> { id, fields });
                    }
                    result.Truncated = stream.Items.Count >= offset + take;
                }
                break;
            default:
                result.Columns.Add("Value");
                result.ColumnTypes.Add("TEXT");
                result.ColumnSortables.Add(true);
                break;
        }
        result.ExecutionTimeMs = sw.Elapsed.TotalMilliseconds;
        return result;
    }

    public async Task<long> CountTableRowsAsync(string? database, string? schema, string table, string? where, CancellationToken cancellationToken = default)
    {
        string type = await KeyTypeAsync(table, cancellationToken).ConfigureAwait(false);
        string cmd = type switch
        {
            "hash" => "HLEN",
            "list" => "LLEN",
            "set" => "SCARD",
            "zset" => "ZCARD",
            "stream" => "XLEN",
            "string" => "",
            _ => "",
        };
        if (cmd.Length == 0)
        {
            RedisValue exists = await _conn.ExecuteAsync(cancellationToken, "EXISTS", table).ConfigureAwait(false);
            return exists is RedisInteger ei ? ei.Value : 0;
        }
        RedisValue reply = await _conn.ExecuteAsync(cancellationToken, cmd, table).ConfigureAwait(false);
        return reply is RedisInteger len ? len.Value : 0;
    }

    public Task<long> UpdateCellAsync(string? database, string? schema, string table, string column, string? newValue, IReadOnlyDictionary<string, string?> keyColumns, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Redis 驱动不支持按行列编辑，请直接执行 Redis 命令。");

    public Task<long> InsertRowAsync(string? database, string? schema, string table, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Redis 驱动不支持按行列插入，请直接执行 Redis 命令。");

    public Task<long> DeleteRowsAsync(string? database, string? schema, string table, IReadOnlyList<IReadOnlyDictionary<string, string?>> keys, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Redis 驱动不支持按行列删除，请直接执行 Redis 命令。");

    public async Task ExecuteDdlAsync(string sql, CancellationToken cancellationToken = default)
    {
        await ExecuteQueryAsync(sql, null, cancellationToken).ConfigureAwait(false);
    }

    public Task<string?> GetObjectSourceAsync(string? database, string? schema, string name, string kind, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    public Task<QueryResult> ExplainAsync(string sql, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Redis 不使用 EXPLAIN。");

    public Task<QueryResult?> FetchMoreAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult<QueryResult?>(null);

    public Task CloseQuerySessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _conn.DisposeAsync().ConfigureAwait(false);
    }
}
