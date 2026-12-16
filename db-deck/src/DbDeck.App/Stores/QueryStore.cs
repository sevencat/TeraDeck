using AwAUI.UI;
using DbDeck.App.Services;
using DbDeck.Core.Drivers;
using DbDeck.Core.Models;

namespace DbDeck.App.Stores;

/// <summary>
/// 查询工作区状态（对应 dbx query store）：SQL 编辑器文本、执行结果、数据浏览、历史与保存的 SQL。
/// </summary>
public sealed partial class QueryStore : ReactiveStore
{
    [State("")] public partial string ConnectionId { get; set; }

    [State("")] public partial string DatabaseName { get; set; }

    [State("-- 在这里编写 SQL，或按 Ctrl+Enter 执行\nselect sqlite_version() as version;")] public partial string SqlText { get; set; }

    [State(false)] public partial bool IsExecuting { get; set; }

    [State("")] public partial string ConnectionLabel { get; set; }

    /// <summary>结果集版本号：执行完成/切换标签时递增，通知结果网格重绘。</summary>
    [State(0)] public partial int ResultVersion { get; set; }

    [State("")] public partial string ResultSummary { get; set; }

    [State("")] public partial string ResultStatus { get; set; }

    [State("")] public partial string ResultError { get; set; }

    /// <summary>数据浏览（表数据）版本号。</summary>
    [State(0)] public partial int DataVersion { get; set; }

    [State("")] public partial string DataTable { get; set; }

    [State("")] public partial string DataSummary { get; set; }

    [State("")] public partial string DataError { get; set; }

    [State(0)] public partial int DataOffset { get; set; }

    [State(100)] public partial int DataPageSize { get; set; }

    [State(0)] public partial int HistoryVersion { get; set; }

    [State(false)] public partial bool ShowHistory { get; set; }

    private readonly List<QueryHistoryItem> _history = [];
    private readonly List<SavedSqlItem> _savedSql = [];
    private QueryResult? _result;
    private QueryResult? _dataResult;

    public QueryResult? Result => _result;

    public QueryResult? DataResult => _dataResult;

    public IReadOnlyList<QueryHistoryItem> History => _history;

    public IReadOnlyList<SavedSqlItem> SavedSql => _savedSql;

    public void LoadHistory()
    {
        _history.Clear();
        _history.AddRange(AppServices.Core.History.List(ConnectionId.Length > 0 ? ConnectionId : null, 200));
        HistoryVersion++;
    }

    public void LoadSavedSql()
    {
        _savedSql.Clear();
        _savedSql.AddRange(AppServices.Core.SavedSql.List());
        HistoryVersion++;
    }

    public void ToggleHistory()
    {
        ShowHistory = !ShowHistory;
        if (ShowHistory) LoadHistory();
    }

    public void UseHistorySql(QueryHistoryItem item)
    {
        SqlText = item.Sql;
        ShowHistory = false;
    }

    public void UseSavedSql(SavedSqlItem item)
    {
        SqlText = item.Sql;
        ShowHistory = false;
    }

    public void DeleteSaved(string id)
    {
        AppServices.Core.SavedSql.Delete(id);
        LoadSavedSql();
    }

    public void SaveCurrentSql(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) name = "未命名查询";
        SavedSqlItem item = AppServices.Core.SavedSql.Save(new SavedSqlItem
        {
            Name = name.Trim(),
            Sql = SqlText,
            ConnectionId = ConnectionId,
            Database = DatabaseName,
        });
        LoadSavedSql();
        ResultStatus = $"已保存 SQL：{item.Name}";
    }

    /// <summary>在查询标签打开指定连接（切换连接时更新标签与历史）。</summary>
    public void BindConnection(ConnectionConfig config, bool keepSql)
    {
        ConnectionId = config.Id;
        ConnectionLabel = config.DisplayName;
        DatabaseName = config.IsFileDatabase ? config.Database : config.Database;
        if (!keepSql)
        {
            SqlText = config.IsFileDatabase
                ? $"-- {config.DisplayName}\nselect name, type from sqlite_master order by type, name;"
                : $"-- {config.DisplayName}\n-- 输入 SQL 后执行";
        }
        _result = null;
        ResultSummary = string.Empty;
        ResultStatus = string.Empty;
        ResultError = string.Empty;
        ResultVersion++;
        ShowHistory = false;
        LoadHistory();
    }

    /// <summary>执行编辑器 SQL（多条语句逐条执行，结果取最后一条查询；错误显示在结果区）。</summary>
    public async Task ExecuteAsync()
    {
        if (IsExecuting) return;
        if (string.IsNullOrWhiteSpace(ConnectionId)) { ResultError = "未选择连接。"; ResultVersion++; return; }
        string sql = SqlText;
        if (string.IsNullOrWhiteSpace(sql)) return;

        IsExecuting = true;
        ResultError = string.Empty;
        ResultSummary = string.Empty;
        ResultStatus = "执行中…";
        ResultVersion++;
        try
        {
            var options = new QueryExecutionOptions { MaxRows = 1000 };
            IDatabaseSession session = AppServices.Core.Queries.GetSession(ConnectionId);
            List<SqlStatementResult> results;
            if (SqlScriptSplitter.Split(sql).Count > 1)
            {
                results = await AppServices.Core.Queries.ExecuteMultiAsync(ConnectionId, sql, options, DatabaseName).ConfigureAwait(false);
            }
            else
            {
                QueryResult single = await AppServices.Core.Queries.ExecuteAsync(ConnectionId, sql, options, DatabaseName).ConfigureAwait(false);
                results = [new SqlStatementResult { Statement = sql, Result = single, Success = true }];
            }
            SqlStatementResult? failed = results.FirstOrDefault(r => !r.Success);
            SqlStatementResult? lastQuery = results.LastOrDefault(r => r.Success && r.Result is { Columns.Count: > 0 });
            SqlStatementResult? lastAny = results.LastOrDefault(r => r.Success);
            QueryResult? shown = lastQuery?.Result ?? lastAny?.Result;

            QueryStoreRunOnUi(() =>
            {
                _result = shown;
                ResultStatus = failed is not null ? "失败" : "成功";
                ResultError = failed?.Error ?? string.Empty;
                ResultSummary = BuildSummary(results, failed);
                ResultVersion++;
                LoadHistory();
            });
        }
        catch (Exception ex)
        {
            QueryStoreRunOnUi(() =>
            {
                _result = null;
                ResultStatus = "失败";
                ResultError = ex.Message;
                ResultSummary = "执行失败";
                ResultVersion++;
                LoadHistory();
            });
        }
        finally
        {
            QueryStoreRunOnUi(() => { IsExecuting = false; ResultVersion++; });
        }
    }

    private static string BuildSummary(List<SqlStatementResult> results, SqlStatementResult? failed)
    {
        SqlStatementResult? last = results.LastOrDefault(r => r.Success && r.Result is not null);
        double totalMs = results.Where(r => r.Result is not null).Sum(r => r.Result!.ExecutionTimeMs);
        if (last?.Result is { Columns.Count: > 0 } q)
        {
            string trunc = q.Truncated ? "（已截断）" : "";
            string stmts = results.Count > 1 ? $" · 语句 {results.Count} 条" : "";
            return $"返回 {q.Rows.Count} 行{trunc} · {totalMs:0.##} ms{stmts}";
        }
        long affected = results.Where(r => r.Success && r.Result is not null).Sum(r => r.Result!.AffectedRows);
        if (failed is not null) return $"失败：{failed.Error}";
        string stmts2 = results.Count > 1 ? $" · 语句 {results.Count} 条" : "";
        return $"影响 {affected} 行 · {totalMs:0.##} ms{stmts2}";
    }

    /// <summary>加载表数据（分页）。</summary>
    public async Task LoadTableDataAsync(string connectionId, string table, int offset = 0)
    {
        if (IsExecuting) return;
        IsExecuting = true;
        DataTable = table;
        DataOffset = offset;
        DataError = string.Empty;
        DataSummary = "加载中…";
        DataVersion++;
        try
        {
            int limit = DataPageSize > 0 ? DataPageSize : 100;
            ConnectionConfig? cfg = AppServices.Core.Connections.GetConfig(connectionId);
            string? db = cfg?.Database;
            QueryResult data = await AppServices.Core.Queries.GetTableDataAsync(connectionId, db, null, table, limit, offset, null, null).ConfigureAwait(false);
            long total = -1;
            try { total = await AppServices.Core.Queries.CountTableRowsAsync(connectionId, db, null, table).ConfigureAwait(false); } catch { }
            QueryStoreRunOnUi(() =>
            {
                _dataResult = data;
                string totalText = total >= 0 ? $"共 {total} 行 · " : "";
                DataSummary = $"{totalText}显示第 {offset + 1}–{offset + data.Rows.Count} 行 · {data.ExecutionTimeMs:0.##} ms";
                DataVersion++;
            });
        }
        catch (Exception ex)
        {
            QueryStoreRunOnUi(() =>
            {
                _dataResult = null;
                DataError = ex.Message;
                DataSummary = "加载失败";
                DataVersion++;
            });
        }
        finally
        {
            QueryStoreRunOnUi(() => { IsExecuting = false; DataVersion++; });
        }
    }

    internal static void QueryStoreRunOnUi(Action action) => ConnectionStore.RunOnUi(action);
}

/// <summary>应用设置 Store：主题、字体、默认驱动等。</summary>
public sealed partial class SettingsStore : ReactiveStore
{
    [State("system")] public partial string Theme { get; set; }

    [State("zh-CN")] public partial string Language { get; set; }

    [State(13.0)] public partial double FontSize { get; set; }

    [State("JetBrains Mono")] public partial string EditorFontFamily { get; set; }

    [State(2)] public partial int EditorTabSize { get; set; }

    [State(false)] public partial bool WordWrap { get; set; }

    [State(false)] public partial bool AutoSave { get; set; }

    [State(true)] public partial bool ConfirmOnClose { get; set; }

    [State(true)] public partial bool SidebarVisible { get; set; }

    [State(false)] public partial bool ShowSystemDatabases { get; set; }

    [State(false)] public partial bool ShowSystemSchemas { get; set; }

    [State(100)] public partial int DefaultPageSize { get; set; }

    [State("mysql")] public partial string DefaultDriver { get; set; }

    [State(30)] public partial int HistoryRetentionDays { get; set; }

    public void LoadFromCore()
    {
        AppSettings s = AppServices.Core.Settings.Current;
        Theme = s.Theme;
        Language = s.Language;
        FontSize = s.FontSize;
        EditorFontFamily = s.EditorFontFamily;
        EditorTabSize = s.EditorTabSize;
        WordWrap = s.WordWrap;
        AutoSave = s.AutoSave;
        ConfirmOnClose = s.ConfirmOnClose;
        SidebarVisible = s.SidebarVisible;
        ShowSystemDatabases = s.ShowSystemDatabases;
        ShowSystemSchemas = s.ShowSystemSchemas;
        DefaultPageSize = s.DefaultPageSize;
        DefaultDriver = s.DefaultDriver;
        HistoryRetentionDays = s.HistoryRetentionDays;
    }

    public AppSettings ToModel(AppSettings? baseModel = null)
    {
        AppSettings b = baseModel ?? AppServices.Core.Settings.Current;
        return b with
        {
            Theme = Theme,
            Language = Language,
            FontSize = FontSize,
            EditorFontFamily = EditorFontFamily,
            EditorTabSize = EditorTabSize,
            WordWrap = WordWrap,
            AutoSave = AutoSave,
            ConfirmOnClose = ConfirmOnClose,
            SidebarVisible = SidebarVisible,
            ShowSystemDatabases = ShowSystemDatabases,
            ShowSystemSchemas = ShowSystemSchemas,
            DefaultPageSize = DefaultPageSize,
            DefaultDriver = DefaultDriver,
            HistoryRetentionDays = HistoryRetentionDays,
        };
    }

    public void Persist() => AppServices.Core.Settings.Save(ToModel());
}
