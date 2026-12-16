using AwAUI.UI;
using DbDeck.App.Services;
using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using DbDeck.Core.Services;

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

    /// <summary>当前执行 id（对应 dbx data tab 的 <c>executionId</c>）：每次执行生成，用于取消。</summary>
    [State("")] public partial string ExecutionId { get; set; }

    /// <summary>是否正在取消（对应 dbx <c>isCancelling</c>）。</summary>
    [State(false)] public partial bool IsCancelling { get; set; }

    /// <summary>取消请求计数（对应 dbx <c>cancelRequestCount</c>）。</summary>
    [State(0)] public partial int CancelRequestCount { get; set; }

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

    /// <summary>数据页总行数（未知为 -1）。</summary>
    [State(-1L)] public partial long DataTotalRows { get; set; }

    /// <summary>数据页是否还有下一页。</summary>
    [State(false)] public partial bool DataHasMore { get; set; }

    /// <summary>数据页加载中。</summary>
    [State(false)] public partial bool DataLoading { get; set; }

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

    /// <summary>取消按钮可用性（对应 dbx <c>canCancelQueryExecution</c>：isExecuting &amp;&amp; !!executionId &amp;&amp; !isCancelling）。</summary>
    public bool CanCancelExecution => IsExecuting && !string.IsNullOrEmpty(ExecutionId) && !IsCancelling;

    /// <summary>数据页总页数（总数未知时为 null，对应 dbx <c>grid.totalPages</c>）。</summary>
    public long? DataTotalPages => ResultPagination.TotalPages(DataTotalRows, DataPageSize);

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

    /// <summary>
    /// 执行编辑器 SQL（多条语句逐条执行，结果取最后一条查询；错误显示在结果区）。
    /// 每次执行生成新的 executionId 登记到 Core 运行中查询注册表，以便通过工具栏“停止”取消。
    /// </summary>
    public async Task ExecuteAsync()
    {
        if (IsExecuting) return;
        if (string.IsNullOrWhiteSpace(ConnectionId)) { ResultError = "未选择连接。"; ResultVersion++; return; }
        string sql = SqlText;
        if (string.IsNullOrWhiteSpace(sql)) return;

        string connectionId = ConnectionId;
        string database = DatabaseName;
        string executionId = Guid.NewGuid().ToString("N");
        ExecutionId = executionId;
        IsCancelling = false;
        ResultError = string.Empty;
        ResultSummary = string.Empty;
        ResultStatus = "加载中…";
        IsExecuting = true;
        ResultVersion++;
        try
        {
            var options = new QueryExecutionOptions { MaxRows = 1000 };
            List<SqlStatementResult> results;
            if (SqlScriptSplitter.Split(sql).Count > 1)
            {
                results = await AppServices.Core.Queries.ExecuteMultiAsync(connectionId, sql, options, database, CancellationToken.None, executionId).ConfigureAwait(false);
            }
            else
            {
                QueryResult single = await AppServices.Core.Queries.ExecuteAsync(connectionId, sql, options, database, CancellationToken.None, executionId).ConfigureAwait(false);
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
        catch (OperationCanceledException)
        {
            QueryStoreRunOnUi(() =>
            {
                if (!string.Equals(ExecutionId, executionId, StringComparison.Ordinal)) return;
                _result = null;
                ResultStatus = "已取消";
                ResultError = string.Empty;
                ResultSummary = "查询已取消";
                ResultVersion++;
                LoadHistory();
            });
        }
        catch (Exception ex)
        {
            QueryStoreRunOnUi(() =>
            {
                if (!string.Equals(ExecutionId, executionId, StringComparison.Ordinal)) return;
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
            QueryStoreRunOnUi(() =>
            {
                // 仅当仍是本次执行时复位；另一次新执行已开始时不要清掉它的状态。
                if (string.Equals(ExecutionId, executionId, StringComparison.Ordinal))
                {
                    IsExecuting = false;
                    IsCancelling = false;
                    ExecutionId = string.Empty;
                }
                ResultVersion++;
            });
        }
    }

    /// <summary>
    /// 请求取消当前执行（对应 dbx <c>cancelTabExecution</c>）：设置 isCancelling、递增 cancelRequestCount，
    /// 以 10s 超时调用 Core 取消。超时或取消失败时清除执行状态并给出错误提示。
    /// </summary>
    public async Task CancelAsync()
    {
        if (!CanCancelExecution) return;
        string executionId = ExecutionId;
        IsCancelling = true;
        CancelRequestCount++;
        ResultStatus = "正在停止…";
        ResultVersion++;
        QueryCancelRegistry registry = AppServices.Core.RunningQueries;
        bool requested;
        bool terminal = false;
        try
        {
            Task<CancellationWaitResult> wait = registry.CancelAndWaitAsync(executionId, QueryCancelRegistry.DefaultCancelWaitTimeout);
            Task finished = await Task.WhenAny(wait, Task.Delay(QueryCancelRegistry.DefaultCancelWaitTimeout)).ConfigureAwait(false);
            if (finished != wait)
            {
                QueryStoreRunOnUi(() =>
                {
                    if (string.Equals(ExecutionId, executionId, StringComparison.Ordinal))
                    {
                        IsExecuting = false;
                        IsCancelling = false;
                        ExecutionId = string.Empty;
                        ResultStatus = "失败";
                        ResultError = "取消请求超时（10 秒）。";
                        ResultSummary = string.Empty;
                        ResultVersion++;
                    }
                });
                return;
            }
            CancellationWaitResult r = await wait.ConfigureAwait(false);
            requested = r.Requested;
            terminal = r.Terminal;
        }
        catch (Exception ex)
        {
            requested = false;
            QueryStoreRunOnUi(() =>
            {
                if (string.Equals(ExecutionId, executionId, StringComparison.Ordinal))
                {
                    IsExecuting = false;
                    IsCancelling = false;
                    ExecutionId = string.Empty;
                    ResultStatus = "失败";
                    ResultError = ex.Message;
                    ResultSummary = string.Empty;
                    ResultVersion++;
                }
            });
            return;
        }
        if (!terminal)
        {
            // 已发出取消但执行尚未到达终态：保持“正在停止…”，由执行任务完成/取消时复位状态。
            _ = requested;
            return;
        }
        QueryStoreRunOnUi(() =>
        {
            if (!string.Equals(ExecutionId, executionId, StringComparison.Ordinal)) return;
            IsCancelling = false;
            ResultVersion++;
        });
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

    /// <summary>加载表数据（分页，对应 dbx <c>refreshDataTabInternal</c> 的 pagination:{limit,offset}）。</summary>
    public async Task LoadTableDataAsync(string connectionId, string table, int offset = 0)
    {
        if (IsExecuting) return;
        IsExecuting = true;
        DataLoading = true;
        DataTable = table;
        DataOffset = Math.Max(0, offset);
        DataError = string.Empty;
        DataHasMore = false;
        DataTotalRows = -1;
        DataSummary = "加载中…";
        DataVersion++;
        try
        {
            int limit = ResultPagination.NormalizePageSize(DataPageSize > 0 ? DataPageSize : ResultPagination.DefaultPageSize);
            ConnectionConfig? cfg = AppServices.Core.Connections.GetConfig(connectionId);
            string? db = cfg?.Database;
            TableDataPage page = await AppServices.Core.Queries.GetTableDataPageAsync(connectionId, db, null, table, limit, DataOffset, null, null).ConfigureAwait(false);
            QueryStoreRunOnUi(() =>
            {
                _dataResult = page.Result;
                DataTotalRows = page.TotalRows;
                DataHasMore = page.HasMore;
                DataOffset = page.Offset;
                int rows = page.Result.Rows.Count;
                string totalText = page.TotalRows >= 0 ? $"共 {page.TotalRows} 行 · " : "";
                string rangeText = rows > 0 ? $"显示第 {page.Offset + 1}–{page.Offset + rows} 行" : "无数据";
                DataSummary = $"{totalText}{rangeText} · {page.Result.ExecutionTimeMs:0.##} ms";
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
            QueryStoreRunOnUi(() => { IsExecuting = false; DataLoading = false; DataVersion++; });
        }
    }

    /// <summary>切换每页行数（对应 dbx <c>setPageSize</c>）：保存到设置默认值，回到第一页重新加载。</summary>
    public void ApplyPageSize(string? text, string connectionId, string table)
    {
        int size = ResultPagination.NormalizePageSize(text, DataPageSize > 0 ? DataPageSize : ResultPagination.DefaultPageSize);
        DataPageSize = size;
        if (!string.IsNullOrEmpty(connectionId) && !string.IsNullOrEmpty(table))
            _ = LoadTableDataAsync(connectionId, table, 0);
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

    [State("pearl")] public partial string ThemePalette { get; set; }

    [State("large")] public partial string CornerStyle { get; set; }

    [State("")] public partial string UiFontFamily { get; set; }

    [State("")] public partial string TableFontFamily { get; set; }

    [State(1.0)] public partial double UiScale { get; set; }

    [State(false)] public partial bool FontSmoothing { get; set; }

    [State("current")] public partial string ExecuteMode { get; set; }

    [State(1.6)] public partial double SqlLineHeight { get; set; }

    [State("app")] public partial string EditorTheme { get; set; }

    [State(true)] public partial bool ConfirmDangerousSqlExecution { get; set; }

    [State(true)] public partial bool ConfirmUnsavedSqlClose { get; set; }

    [State(null)] public partial AppCustomUiColors? CustomUiColors { get; set; }

    [State(null)] public partial AppCustomUiColors? CustomUiColorsDark { get; set; }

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
        ThemePalette = s.ThemePalette;
        CornerStyle = s.CornerStyle;
        UiFontFamily = s.UiFontFamily;
        TableFontFamily = s.TableFontFamily;
        UiScale = s.UiScale;
        FontSmoothing = s.FontSmoothing;
        ExecuteMode = s.ExecuteMode;
        SqlLineHeight = s.SqlLineHeight;
        EditorTheme = s.EditorTheme;
        ConfirmDangerousSqlExecution = s.ConfirmDangerousSqlExecution;
        ConfirmUnsavedSqlClose = s.ConfirmUnsavedSqlClose;
        CustomUiColors = s.CustomUiColors;
        CustomUiColorsDark = s.CustomUiColorsDark;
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
            ThemePalette = ThemePalette,
            CornerStyle = CornerStyle,
            UiFontFamily = UiFontFamily,
            TableFontFamily = TableFontFamily,
            UiScale = UiScale,
            FontSmoothing = FontSmoothing,
            ExecuteMode = ExecuteMode,
            SqlLineHeight = SqlLineHeight,
            EditorTheme = EditorTheme,
            ConfirmDangerousSqlExecution = ConfirmDangerousSqlExecution,
            ConfirmUnsavedSqlClose = ConfirmUnsavedSqlClose,
            CustomUiColors = CustomUiColors,
            CustomUiColorsDark = CustomUiColorsDark,
        };
    }

    public void Persist() => AppServices.Core.Settings.Save(ToModel());
}
