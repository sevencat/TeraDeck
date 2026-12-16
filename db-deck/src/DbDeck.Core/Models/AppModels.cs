using DbDeck.Core.Services;

namespace DbDeck.Core.Models;

/// <summary>数据库能力开关（对应 dbx 连接描述符 <c>capabilities</c>）。</summary>
public sealed record DriverCapabilities
{
    public bool QueryExecution { get; init; } = true;

    public bool MetadataBrowse { get; init; } = true;

    public bool ObjectBrowser { get; init; } = true;

    public bool TableDataEdit { get; init; } = true;

    public bool SqlExplain { get; init; }

    public bool SqlFormat { get; init; } = true;

    public bool DatabaseExport { get; init; } = true;

    public bool TableImport { get; init; } = true;

    public bool BackupRestore { get; init; }

    public bool Schemas { get; init; } = true;

    public bool MultipleStatements { get; init; } = true;

    public bool Transactions { get; init; } = true;

    public bool Pagination { get; init; } = true;

    public bool Ssl { get; init; } = true;

    public bool SshTunnel { get; init; } = true;

    public bool UserManagement { get; init; }

    public bool ProcessList { get; init; }

    public bool KeyValue { get; init; }

    public bool Document { get; init; }

    public bool FileDatabase { get; init; }
}

/// <summary>连接类型描述符（运行时读取自 dbx <c>plugins/connection-types/*.yaml</c>）。</summary>
public sealed record ConnectionTypeDescriptor
{
    public string DbType { get; init; } = "";

    public int Order { get; init; } = 100;

    public string Label { get; init; } = "";

    public string? Dialect { get; init; }

    public string RuntimeMode { get; init; } = "native";

    public string McpMode { get; init; } = "direct";

    public int DefaultPort { get; init; }

    public bool LocalFile { get; init; }

    public bool SingleConnectionPool { get; init; }

    public bool MetadataConnectionScoped { get; init; } = true;

    public bool SkipTcpProbe { get; init; }

    public bool SpecializedSurface { get; init; }

    public string? FormKind { get; init; }

    public Dictionary<string, bool> Traits { get; init; } = new();

    public DriverCapabilities Capabilities { get; init; } = new();

    public string? DefaultDatabase { get; init; }

    public string? DefaultUsername { get; init; }

    public string? Category { get; init; }
}

/// <summary>应用设置（dbx <c>AppSettings</c> / settings store 的核心字段）。</summary>
public sealed record AppSettings
{
    public string Theme { get; init; } = "system"; // light | dark | system

    public string Language { get; init; } = "zh-CN";

    public double FontSize { get; init; } = 13;

    public string FontFamily { get; init; } = "system";

    public string EditorFontFamily { get; init; } = AppFonts.DefaultMonoFontFamily;

    public int EditorTabSize { get; init; } = 2;

    public bool WordWrap { get; init; }

    public bool AutoSave { get; init; }

    public bool ConfirmOnClose { get; init; } = true;

    public bool ShowSystemDatabases { get; init; }

    public bool ShowSystemSchemas { get; init; }

    public bool SidebarVisible { get; init; } = true;

    public double SidebarWidth { get; init; } = 280;

    public string? BackgroundImage { get; init; }

    public string? BackgroundOpacity { get; init; }

    public string? LastDatabase { get; init; }

    public bool CompactMode { get; init; }

    public int HistoryRetentionDays { get; init; } = 30;

    public bool AutoLimitQuery { get; init; }

    public int DefaultPageSize { get; init; } = 100;

    public string DefaultDriver { get; init; } = "mysql";

    // ---- 外观（dbx appAppearance / appTheme / appFonts）----

    /// <summary>配色主题（dbx <c>themePalette</c>）：pearl | mist | graphite | cobalt | sage | amber | blush | vscode | idea | xcode | jetbrains | cursor | claude | custom。</summary>
    public string ThemePalette { get; init; } = "pearl";

    /// <summary>圆角样式（dbx <c>cornerStyle</c>）：none | small | large。</summary>
    public string CornerStyle { get; init; } = "large";

    /// <summary>自定义配色（亮色编辑集，dbx <c>customUiColors</c>）；null 时取亮色默认值。</summary>
    public AppCustomUiColors? CustomUiColors { get; init; }

    /// <summary>自定义配色（深色编辑集，dbx <c>customUiColorsDark</c>）；null 时取深色默认值。</summary>
    public AppCustomUiColors? CustomUiColorsDark { get; init; }

    /// <summary>界面字体（dbx <c>uiFontFamily</c>，CSS 字体栈）。</summary>
    public string UiFontFamily { get; init; } = AppFonts.DefaultUiFontFamily;

    /// <summary>查询结果网格字体（dbx <c>tableFontFamily</c>，CSS 字体栈）。</summary>
    public string TableFontFamily { get; init; } = AppFonts.DefaultDataGridFontFamily;

    /// <summary>界面缩放（dbx <c>uiScale</c>，0.7..2）。</summary>
    public double UiScale { get; init; } = 1;

    /// <summary>字体平滑（dbx <c>fontSmoothing</c>）。</summary>
    public bool FontSmoothing { get; init; }

    /// <summary>执行模式（dbx <c>executeMode</c>）：current | all。</summary>
    public string ExecuteMode { get; init; } = "current";

    // ---- 编辑器（dbx editorSettings）----

    /// <summary>SQL 行高（dbx <c>sqlLineHeight</c>，1.2..2.4，步进 0.1）。</summary>
    public double SqlLineHeight { get; init; } = 1.6;

    /// <summary>编辑器主题（dbx <c>theme</c>，取值见 <see cref="SettingsTransfer.EditorThemeValues"/>）；与外观 <see cref="Theme"/> 无关。</summary>
    public string EditorTheme { get; init; } = "app";

    /// <summary>执行危险 SQL 前确认（dbx <c>confirmDangerousSqlExecution</c>）。</summary>
    public bool ConfirmDangerousSqlExecution { get; init; } = true;

    /// <summary>关闭含未保存 SQL 的标签页前确认（dbx <c>confirmUnsavedSqlClose</c>）。</summary>
    public bool ConfirmUnsavedSqlClose { get; init; } = true;
}

/// <summary>查询历史条目（dbx <c>QueryHistoryItem</c>）。</summary>
public sealed record QueryHistoryItem
{
    public long Id { get; init; }

    public string ConnectionId { get; init; } = "";

    public string Database { get; init; } = "";

    public string Sql { get; init; } = "";

    public string? Status { get; init; }

    public double ExecutionTimeMs { get; init; }

    public long RowCount { get; init; }

    public string ExecutedAt { get; init; } = "";

    public string? ErrorMessage { get; init; }
}

/// <summary>保存的 SQL（dbx <c>SavedSqlItem</c>）。</summary>
public sealed record SavedSqlItem
{
    public string Id { get; init; } = "";

    public string Name { get; init; } = "";

    public string Folder { get; init; } = "";

    public string Sql { get; init; } = "";

    public string ConnectionId { get; init; } = "";

    public string Database { get; init; } = "";

    public string CreatedAt { get; init; } = "";

    public string UpdatedAt { get; init; } = "";
}

/// <summary>全局导航目标（结果集/对象导航，对应 dbx <c>GlobalNavigationEntry</c>）。</summary>
public sealed record NavigationEntry
{
    public string Id { get; init; } = "";

    public string Kind { get; init; } = ""; // table | query | object | history | settings ...

    public string Title { get; init; } = "";

    public string? ConnectionId { get; init; }

    public string? Database { get; init; }

    public string? Schema { get; init; }

    public string? Table { get; init; }

    public string? Sql { get; init; }
}

/// <summary>表格数据编辑保存项。</summary>
public sealed record CellEdit
{
    public int RowIndex { get; init; }

    public string Column { get; init; } = "";

    /// <summary>原始值（用于 WHERE 定位行）。</summary>
    public string? OriginalValue { get; init; }

    public string? NewValue { get; init; }

    public bool IsNull { get; init; }
}

public enum QueryStatus
{
    Success,
    Error,
    Cancelled,
}
