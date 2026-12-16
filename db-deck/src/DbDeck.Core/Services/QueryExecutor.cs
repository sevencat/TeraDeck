using System.Diagnostics;
using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using DbDeck.Core.Persistence;

namespace DbDeck.Core.Services;

/// <summary>
/// 查询执行门面（对应 dbx 的 query 执行命令）：统一处理会话查找、执行选项、历史记录落库。
/// </summary>
public sealed class QueryExecutor
{
    private readonly ConnectionManager _connections;
    private readonly StateStore _state;
    private readonly QueryCancelRegistry _cancel;

    public QueryExecutor(ConnectionManager connections, StateStore state, QueryCancelRegistry? cancelRegistry = null)
    {
        _connections = connections;
        _state = state;
        _cancel = cancelRegistry ?? new QueryCancelRegistry();
    }

    /// <summary>运行中查询注册表：供 UI 按 executionId 取消执行与等待终态。</summary>
    public QueryCancelRegistry RunningQueries => _cancel;

    /// <summary>在当前连接会话执行单条 SQL，并把执行记录写入查询历史；提供 executionId 时登记到 <see cref="RunningQueries"/> 以便取消。</summary>
    public async Task<QueryResult> ExecuteAsync(string connectionId, string sql, QueryExecutionOptions? options = null, string? database = null, CancellationToken cancellationToken = default, string? executionId = null)
    {
        IDatabaseSession session = GetSession(connectionId);
        QueryRegistration? registration = RegisterExecution(executionId, connectionId, database ?? session.CurrentDatabase);
        using CancellationTokenSource? linked = registration is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, registration.Token);
        CancellationToken token = linked?.Token ?? cancellationToken;
        var sw = Stopwatch.StartNew();
        Exception? error = null;
        try
        {
            token.ThrowIfCancellationRequested();
            QueryResult result = await session.ExecuteQueryAsync(sql, options ?? new QueryExecutionOptions(), token).ConfigureAwait(false);
            sw.Stop();
            long rowCount = result.Rows.Count > 0 ? result.Rows.Count : result.AffectedRows;
            AddHistory(connectionId, database ?? session.CurrentDatabase, sql, QueryStatus.Success, result.ExecutionTimeMs > 0 ? result.ExecutionTimeMs : sw.Elapsed.TotalMilliseconds, rowCount, null);
            return result;
        }
        catch (Exception ex)
        {
            error = ex;
            sw.Stop();
            AddHistory(connectionId, database ?? session.CurrentDatabase, sql, ex is OperationCanceledException ? QueryStatus.Cancelled : QueryStatus.Error, sw.Elapsed.TotalMilliseconds, 0, ex.Message);
            throw;
        }
        finally
        {
            registration?.FinishWithDatabaseResult(error);
            linked?.Dispose();
        }
    }

    /// <summary>执行可能包含多条语句的 SQL 脚本，逐条返回结果；整段脚本记入一条历史。</summary>
    public async Task<List<SqlStatementResult>> ExecuteMultiAsync(string connectionId, string sql, QueryExecutionOptions? options = null, string? database = null, CancellationToken cancellationToken = default, string? executionId = null)
    {
        IDatabaseSession session = GetSession(connectionId);
        QueryRegistration? registration = RegisterExecution(executionId, connectionId, database ?? session.CurrentDatabase);
        using CancellationTokenSource? linked = registration is null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, registration.Token);
        CancellationToken token = linked?.Token ?? cancellationToken;
        var sw = Stopwatch.StartNew();
        Exception? error = null;
        try
        {
            token.ThrowIfCancellationRequested();
            List<SqlStatementResult> results = await session.ExecuteMultiAsync(sql, options ?? new QueryExecutionOptions(), token).ConfigureAwait(false);
            sw.Stop();
            SqlStatementResult? failed = results.FirstOrDefault(r => !r.Success);
            long rows = results.Where(r => r.Success).Sum(r => r.Result?.Rows.Count ?? 0);
            AddHistory(connectionId, database ?? session.CurrentDatabase, sql, failed is null ? QueryStatus.Success : QueryStatus.Error, sw.Elapsed.TotalMilliseconds, rows, failed?.Error);
            return results;
        }
        catch (Exception ex)
        {
            error = ex;
            sw.Stop();
            AddHistory(connectionId, database ?? session.CurrentDatabase, sql, ex is OperationCanceledException ? QueryStatus.Cancelled : QueryStatus.Error, sw.Elapsed.TotalMilliseconds, 0, ex.Message);
            throw;
        }
        finally
        {
            registration?.FinishWithDatabaseResult(error);
            linked?.Dispose();
        }
    }

    private QueryRegistration? RegisterExecution(string? executionId, string connectionId, string? database)
    {
        if (string.IsNullOrWhiteSpace(executionId)) return null;
        QueryTaskMetadata metadata = QueryTaskMetadata.Query(connectionId, database, executionId);
        return _cancel.RegisterTask(executionId, metadata, rememberCompletion: true);
    }

    public IDatabaseSession GetSession(string connectionId) =>
        _connections.GetSession(connectionId) ?? throw new InvalidOperationException($"连接未建立或已断开：{connectionId}");

    public Task<QueryResult> ExplainAsync(string connectionId, string sql, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).ExplainAsync(sql, cancellationToken);

    public Task<List<DatabaseInfo>> ListDatabasesAsync(string connectionId, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).ListDatabasesAsync(cancellationToken);

    public Task<List<SchemaInfo>> ListSchemasAsync(string connectionId, string? database, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).ListSchemasAsync(database, cancellationToken);

    public Task<List<TableInfo>> ListTablesAsync(string connectionId, string? database, string? schema, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).ListTablesAsync(database, schema, cancellationToken);

    public Task<List<TreeItem>> ListTableObjectsAsync(string connectionId, string? database, string? schema, string table, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).ListTableObjectsAsync(database, schema, table, cancellationToken);

    public Task<TableSchemaInfo> GetTableSchemaAsync(string connectionId, string? database, string? schema, string table, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).GetTableSchemaAsync(database, schema, table, cancellationToken);

    public Task<List<ColumnInfo>> GetColumnsAsync(string connectionId, string? database, string? schema, string table, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).GetColumnsAsync(database, schema, table, cancellationToken);

    public Task<QueryResult> GetTableDataAsync(string connectionId, string? database, string? schema, string table, int limit = 100, int offset = 0, string? orderBy = null, string? where = null, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).GetTableDataAsync(database, schema, table, limit, offset, orderBy, where, cancellationToken);

    /// <summary>
    /// 读取表数据的一页（对应 dbx <c>refreshDataTabInternal</c> 的 <c>pagination:{limit,offset}</c>）：
    /// 以 limit+1 探测是否还有下一页，并统计总行数（统计失败时 TotalRows=-1）。
    /// </summary>
    public async Task<TableDataPage> GetTableDataPageAsync(string connectionId, string? database, string? schema, string table, int limit, int offset, string? orderBy = null, string? where = null, CancellationToken cancellationToken = default)
    {
        IDatabaseSession session = GetSession(connectionId);
        int size = ResultPagination.NormalizePageSize(limit);
        int start = Math.Max(0, offset);
        QueryResult result = await session.GetTableDataAsync(database, schema, table, size + 1, start, orderBy, where, cancellationToken).ConfigureAwait(false);
        bool hasMore = result.Rows.Count > size;
        if (hasMore)
        {
            result.Rows.RemoveAt(result.Rows.Count - 1);
            if (result.RawRows.Count > size) result.RawRows.RemoveAt(result.RawRows.Count - 1);
        }
        long total = -1;
        try { total = await session.CountTableRowsAsync(database, schema, table, where, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch { }
        if (total >= 0) hasMore = start + result.Rows.Count < total;
        return new TableDataPage
        {
            Result = result,
            Table = table,
            Offset = start,
            PageSize = size,
            TotalRows = total,
            HasMore = hasMore,
        };
    }

    public Task<long> CountTableRowsAsync(string connectionId, string? database, string? schema, string table, string? where = null, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).CountTableRowsAsync(database, schema, table, where, cancellationToken);

    public Task<long> UpdateCellAsync(string connectionId, string? database, string? schema, string table, string column, string? newValue, IReadOnlyDictionary<string, string?> keyColumns, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).UpdateCellAsync(database, schema, table, column, newValue, keyColumns, cancellationToken);

    public Task<long> InsertRowAsync(string connectionId, string? database, string? schema, string table, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).InsertRowAsync(database, schema, table, values, cancellationToken);

    public Task<long> DeleteRowsAsync(string connectionId, string? database, string? schema, string table, IReadOnlyList<IReadOnlyDictionary<string, string?>> keys, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).DeleteRowsAsync(database, schema, table, keys, cancellationToken);

    public Task ExecuteDdlAsync(string connectionId, string sql, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).ExecuteDdlAsync(sql, cancellationToken);

    public Task<string?> GetObjectSourceAsync(string connectionId, string? database, string? schema, string name, string kind, CancellationToken cancellationToken = default) =>
        GetSession(connectionId).GetObjectSourceAsync(database, schema, name, kind, cancellationToken);

    private void AddHistory(string connectionId, string database, string sql, QueryStatus status, double ms, long rows, string? error)
    {
        try
        {
            _state.AddHistory(new QueryHistoryItem
            {
                ConnectionId = connectionId,
                Database = database,
                Sql = sql,
                Status = status.ToString().ToLowerInvariant(),
                ExecutionTimeMs = ms,
                RowCount = rows,
                ExecutedAt = DateTime.UtcNow.ToString("O"),
                ErrorMessage = error,
            });
        }
        catch
        {
            // 历史记录失败不影响查询返回。
        }
    }
}

/// <summary>应用设置服务（对应 dbx settings store / <c>get_settings</c>/<c>save_settings</c>）。</summary>
public sealed class SettingsService
{
    private readonly StateStore _state;
    private AppSettings _current;

    public SettingsService(StateStore state)
    {
        _state = state;
        _current = state.LoadSettings();
    }

    public AppSettings Current => _current;

    public AppSettings Save(AppSettings settings)
    {
        settings = WithNormalizedDefaults(settings);
        _current = settings;
        _state.SaveSettings(settings);
        return settings;
    }

    /// <summary>
    /// dbx <c>normalizeEditorSettings</c> / <c>DEFAULT_EDITOR_SETTINGS</c>：空字体值回退默认栈。
    /// dbx 中 <c>uiFontFamily</c>（""，界面使用 DBX 默认）与 <c>tableFontFamily</c>（""，网格使用默认栈）的空串本身是有意义的
    /// “未自定义”哨兵，必须原样保留；只有编辑器字体 <c>fontFamily</c> 的默认值是等宽默认栈 <see cref="AppFonts.DefaultMonoFontFamily"/>。
    /// </summary>
    public static AppSettings WithNormalizedDefaults(AppSettings settings) => settings with
    {
        EditorFontFamily = string.IsNullOrWhiteSpace(settings.EditorFontFamily) ? AppFonts.DefaultMonoFontFamily : settings.EditorFontFamily,
    };

    public AppSettings Update(Func<AppSettings, AppSettings> mutate) => Save(mutate(_current));
}

/// <summary>查询历史服务。</summary>
public sealed class HistoryService
{
    private readonly StateStore _state;

    public HistoryService(StateStore state) => _state = state;

    public List<QueryHistoryItem> List(string? connectionId = null, int limit = 200) => _state.LoadHistory(connectionId, limit);

    public void Delete(long id) => _state.DeleteHistoryItem(id);

    public void Clear() => _state.ClearHistory();
}

/// <summary>保存的 SQL 服务。</summary>
public sealed class SavedSqlService
{
    private readonly StateStore _state;

    public SavedSqlService(StateStore state) => _state = state;

    public List<SavedSqlItem> List() => _state.LoadSavedSql();

    public SavedSqlItem Save(SavedSqlItem item)
    {
        string now = DateTime.UtcNow.ToString("O");
        SavedSqlItem normalized = item with
        {
            Id = string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N") : item.Id,
            CreatedAt = string.IsNullOrWhiteSpace(item.CreatedAt) ? now : item.CreatedAt,
            UpdatedAt = now,
        };
        _state.SaveSqlItem(normalized);
        return normalized;
    }

    public void Delete(string id) => _state.DeleteSqlItem(id);
}
