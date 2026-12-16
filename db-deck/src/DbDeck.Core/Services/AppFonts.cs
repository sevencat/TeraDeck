namespace DbDeck.Core.Services;

/// <summary>dbx <c>lib/app/appFonts.ts</c> 的逐条移植：默认字体栈、等宽预设与字体族名解析。</summary>
public static class AppFonts
{
    public const string AppFontSansCssVar = "--font-sans";
    public const string FontMonoCssVar = "--font-mono";
    public const string EditorFontFamilyCssVar = "--dbx-editor-font-family";
    public const string DataGridFontFamilyCssVar = "--dbx-data-grid-font-family";

    public const string NonCjkSystemFallbackFonts = "\"Segoe UI\", \"Helvetica Neue\", Arial, \"Noto Sans\", Roboto, \"Liberation Sans\", \"DejaVu Sans\"";

    public const string DefaultUiFontFamily = "\"Geist Variable\", " + NonCjkSystemFallbackFonts + ", \"PingFang SC\", \"Hiragino Sans GB\", \"Microsoft YaHei\", system-ui, sans-serif";

    public const string DefaultMonoFallbackFonts = "ui-monospace, SFMono-Regular, \"SF Mono\", Menlo, Consolas, monospace, \"PingFang SC\", \"Hiragino Sans GB\", \"Microsoft YaHei\"";

    public const string DefaultMonoFontFamily = "'Fira Code', 'Cascadia Code', 'Cascadia Mono', 'JetBrains Mono', " + DefaultMonoFallbackFonts;

    public const string DefaultDataGridFontFamily = "\"Geist Variable Tabular\", \"Geist Variable\", " + NonCjkSystemFallbackFonts + ", \"PingFang SC\", \"Hiragino Sans GB\", \"Microsoft YaHei\", sans-serif";

    public const string SystemUiFontFamily = "system-ui, -apple-system, BlinkMacSystemFont, \"Segoe UI\", sans-serif";

    private const string LegacyMonoCjkFallbackFonts = "\"PingFang SC\", \"Hiragino Sans GB\", \"Microsoft YaHei\", monospace";

    /// <summary>旧版比例字体默认值 → 新版默认值。</summary>
    public static IReadOnlyDictionary<string, string> LegacyProportionalFontMap { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["\"Geist Variable\", \"PingFang SC\", \"Hiragino Sans GB\", \"Microsoft YaHei\", \"Segoe UI\", system-ui, sans-serif"] = DefaultUiFontFamily,
        ["\"Geist Variable Tabular\", \"Geist Variable\", \"PingFang SC\", \"Hiragino Sans GB\", \"Microsoft YaHei\", sans-serif"] = DefaultDataGridFontFamily,
    };

    /// <summary>等宽字体预设（dbx <c>FONT_FAMILIES</c>）。</summary>
    public static IReadOnlyList<FontFamilyOption> FontFamilies { get; } =
    [
        new(DefaultMonoFontFamily, "Fira Code"),
        new("'JetBrains Mono', 'Fira Code', " + DefaultMonoFallbackFonts, "JetBrains Mono"),
        new("'Cascadia Code', 'Cascadia Mono', " + DefaultMonoFallbackFonts, "Cascadia Code"),
        new("'Source Code Pro', " + DefaultMonoFallbackFonts, "Source Code Pro"),
        new("'SF Mono', 'Menlo', " + DefaultMonoFallbackFonts, "SF Mono / Menlo"),
        new("'Consolas', 'Courier New', " + DefaultMonoFallbackFonts, "Consolas"),
        new(DefaultMonoFallbackFonts, "System Monospace"),
    ];

    /// <summary>旧版等宽预设 → 新版默认字体栈。</summary>
    public static IReadOnlyDictionary<string, string> LegacyPresetFontMap { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["'Fira Code', 'Cascadia Code', 'Cascadia Mono', 'JetBrains Mono', monospace"] = DefaultMonoFontFamily,
        [$"'Fira Code', 'Cascadia Code', 'Cascadia Mono', 'JetBrains Mono', {LegacyMonoCjkFallbackFonts}"] = DefaultMonoFontFamily,
        ["'JetBrains Mono', 'Fira Code', monospace"] = "'JetBrains Mono', 'Fira Code', " + DefaultMonoFallbackFonts,
        [$"'JetBrains Mono', 'Fira Code', {LegacyMonoCjkFallbackFonts}"] = "'JetBrains Mono', 'Fira Code', " + DefaultMonoFallbackFonts,
        ["'Cascadia Code', 'Cascadia Mono', monospace"] = "'Cascadia Code', 'Cascadia Mono', " + DefaultMonoFallbackFonts,
        [$"'Cascadia Code', 'Cascadia Mono', {LegacyMonoCjkFallbackFonts}"] = "'Cascadia Code', 'Cascadia Mono', " + DefaultMonoFallbackFonts,
        ["'Source Code Pro', monospace"] = "'Source Code Pro', " + DefaultMonoFallbackFonts,
        [$"'Source Code Pro', {LegacyMonoCjkFallbackFonts}"] = "'Source Code Pro', " + DefaultMonoFallbackFonts,
        ["'SF Mono', 'Menlo', monospace"] = "'SF Mono', 'Menlo', " + DefaultMonoFallbackFonts,
        [$"'SF Mono', 'Menlo', {LegacyMonoCjkFallbackFonts}"] = "'SF Mono', 'Menlo', " + DefaultMonoFallbackFonts,
        ["'Consolas', 'Courier New', monospace"] = "'Consolas', 'Courier New', " + DefaultMonoFallbackFonts,
        [$"'Consolas', 'Courier New', {LegacyMonoCjkFallbackFonts}"] = "'Consolas', 'Courier New', " + DefaultMonoFallbackFonts,
        ["monospace"] = DefaultMonoFallbackFonts,
        [LegacyMonoCjkFallbackFonts] = DefaultMonoFallbackFonts,
    };

    public static string CssFontFamilyForName(string name)
    {
        string escaped = name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
        return $"'{escaped}', {DefaultMonoFallbackFonts}";
    }

    public static string ReadableFontFamily(string value)
    {
        string first = value.Split(',')[0].Trim();
        if (first.Length == 0) first = value;
        if (first.Length > 0 && (first[0] == '\'' || first[0] == '"')) first = first[1..];
        if (first.Length > 0 && (first[^1] == '\'' || first[^1] == '"')) first = first[..^1];
        return first.Replace("\\'", "'", StringComparison.Ordinal);
    }

    public static string NormalizeCustomFontFamilyInput(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.Length == 0) return "";
        if (trimmed.Contains(',') || trimmed.Contains('\'') || trimmed.Contains('"')) return trimmed;
        return CssFontFamilyForName(trimmed);
    }

    // ---- dbx lib/app/fontFamilyOptions.ts ----

    /// <summary>预设字体值 → 标签（含旧版预设值映射到新预设的标签，找不到时回退 "System Monospace"）。</summary>
    static readonly Dictionary<string, string> PresetFontLabels = BuildPresetFontLabels();

    /// <summary>预设字体值集合（<c>FONT_FAMILIES</c> 的值加 <c>LEGACY_PRESET_FONT_MAP</c> 的键）。</summary>
    static readonly HashSet<string> PresetFontValues = new(
        FontFamilies.Select(f => f.Value).Concat(LegacyPresetFontMap.Keys), StringComparer.Ordinal);

    static Dictionary<string, string> BuildPresetFontLabels()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (FontFamilyOption font in FontFamilies) map[font.Value] = font.Label;
        foreach ((string legacy, string newValue) in LegacyPresetFontMap)
        {
            string? label = FontFamilies.FirstOrDefault(f => f.Value == newValue)?.Label ?? "System Monospace";
            map[legacy] = label;
        }
        return map;
    }

    /// <summary>dbx <c>buildFontFamilyOptions</c>：去重合并 leading、等宽预设、系统字体（按名称转为 CSS 字体栈）与已选值。</summary>
    public static IReadOnlyList<string> BuildFontFamilyOptions(
        IEnumerable<string> systemFontNames,
        IEnumerable<string>? selectedValues = null,
        IEnumerable<string>? leadingValues = null)
    {
        List<string> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        void Add(string value)
        {
            if (seen.Add(value)) result.Add(value);
        }
        foreach (string v in leadingValues ?? []) Add(v);
        foreach (FontFamilyOption f in FontFamilies) Add(f.Value);
        foreach (string name in systemFontNames) Add(CssFontFamilyForName(name));
        foreach (string v in selectedValues ?? [])
        {
            if (!string.IsNullOrEmpty(v)) Add(v);
        }
        return result;
    }

    /// <summary>dbx <c>displayFontFamily</c>：预设（含旧版）显示预设标签，否则显示首个字体族名。</summary>
    public static string DisplayFontFamily(string value)
    {
        if (PresetFontLabels.TryGetValue(value, out string? label)) return label;
        return ReadableFontFamily(value);
    }

    public static bool IsPresetFontFamily(string value) => PresetFontValues.Contains(value);

    /// <summary>
    /// dbx <c>displayUiFontFamily</c>：<c>SystemUiFontFamily</c> → 系统默认、<c>DefaultUiFontFamily</c> → 应用默认，
    /// 其余同 <see cref="DisplayFontFamily"/>。
    /// </summary>
    public static string DisplayUiFontFamily(string value, string systemDefaultLabel, string appDefaultLabel)
    {
        if (value == SystemUiFontFamily) return systemDefaultLabel;
        if (value == DefaultUiFontFamily) return appDefaultLabel;
        return DisplayFontFamily(value);
    }

    /// <summary>界面字体下拉选项（dbx <c>uiFontOptions</c>）：[SYSTEM_UI, DEFAULT_UI, ...systemFontOptions, 已选值] 去重。</summary>
    public static IReadOnlyList<string> BuildUiFontOptions(IEnumerable<string> systemFontNames, string? selectedValue, string? monoSelectedValue = null)
    {
        List<string> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string v in new[] { SystemUiFontFamily, DefaultUiFontFamily }.Concat(BuildFontFamilyOptions(systemFontNames, [monoSelectedValue ?? ""])))
        {
            if (seen.Add(v)) result.Add(v);
        }
        if (!string.IsNullOrEmpty(selectedValue) && seen.Add(selectedValue)) result.Add(selectedValue);
        return result;
    }

    /// <summary>查询结果网格字体下拉选项（dbx <c>tableFontOptions</c>）。</summary>
    public static IReadOnlyList<string> BuildTableFontOptions(IEnumerable<string> systemFontNames, string? selectedValue) =>
        BuildFontFamilyOptions(systemFontNames, [selectedValue ?? ""], [DefaultDataGridFontFamily]);
}

/// <summary>字体预设项（值与标签）。</summary>
public sealed record FontFamilyOption(string Value, string Label);
