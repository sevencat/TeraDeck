using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DbDeck.Core.Models;

namespace DbDeck.Core.Services;

/// <summary>设置导入导出的错误码（dbx <c>lib/settings/settingsTransfer.ts</c> 的 <c>reason</c>）。</summary>
public static class SettingsTransferErrors
{
    public const string TooLarge = "too-large";
    public const string InvalidJson = "invalid-json";
    public const string UnsupportedVersion = "unsupported-version";
    public const string InvalidStructure = "invalid-structure";
    public const string InvalidFields = "invalid-fields";
    public const string EmptySettings = "empty-settings";
}

/// <summary>导入结果。失败时 <see cref="Reason"/> 为 <see cref="SettingsTransferErrors"/> 之一，<see cref="Detail"/> 为细节（版本号或无效字段列表）。</summary>
public sealed record SettingsTransferParseResult
{
    public bool Ok { get; init; }

    public string? Reason { get; init; }

    public string? Detail { get; init; }

    public string? AppVersion { get; init; }

    public string? ExportedAt { get; init; }

    /// <summary>按 dbx 固定顺序排列的受影响类别：appearance, editor, formatter, navigation, data, shortcuts, snippets, other。</summary>
    public IReadOnlyList<string> Categories { get; init; } = [];

    public AppSettings Settings { get; init; } = new();

    public IReadOnlyList<string> ImportedKeys { get; init; } = [];

    public string? ThemeMode { get; init; }

    internal static SettingsTransferParseResult Fail(string reason, string? detail = null) => new() { Ok = false, Reason = reason, Detail = detail };
}

/// <summary>
/// 设置导入导出（dbx <c>lib/settings/settingsTransfer.ts</c>）。文件格式 v1：
/// <c>{ formatVersion: 1, app: { name: "dbx", version? }, exportedAt, settings: { editor: {…}, appearance: { themeMode } } }</c>。
/// 解析流程与 dbx 完全一致：大小限制 → JSON → 版本 → 结构 → appearance.themeMode → 字段存在性 → 原始 JSON 类型校验 →
/// 归一化回环校验（值必须与归一化结果一致）→ 汇总类别。<see cref="AppSettings"/> 只承载 DbDeck 已持久化的键，
/// 其余 dbx 键在文件里出现时按未知键忽略。
/// </summary>
public static class SettingsTransfer
{
    public const int FormatVersion = 1;
    public const int MaxFileBytes = 5 * 1024 * 1024;
    public const string AppName = "dbx";
    public const string DefaultEditorTheme = "app";
    public const double MinFontSize = 10;
    public const double MaxFontSize = 24;
    public const double DefaultLineHeight = 1.6;
    public const double MinLineHeight = 1.2;
    public const double MaxLineHeight = 2.4;
    public const int MinPageSize = 1;
    public const int MaxPageSize = 1_000_000;

    /// <summary>dbx <c>EDITOR_THEMES</c> 的取值集合。</summary>
    public static IReadOnlyList<string> EditorThemeValues { get; } =
    [
        "app", "one-dark", "vscode-dark", "vscode-light", "nord", "okaidia", "material", "duotone-light", "duotone-dark",
        "xcode", "xcode-dark", "idea-light", "idea-dark", "jetbrains-light", "jetbrains-dark", "cursor-light", "cursor-dark",
        "claude-light", "claude-dark", "custom",
    ];

    /// <summary>DbDeck 持久化的键在 dbx <c>DEFAULT_EDITOR_SETTINGS</c> 中的 JSON 类型以及所属类别。</summary>
    static readonly (string Key, string Kind, string Category)[] SupportedKeys =
    [
        ("fontFamily", "string", "appearance"),
        ("fontSize", "number", "appearance"),
        ("sqlLineHeight", "number", "editor"),
        ("tableFontFamily", "string", "appearance"),
        ("uiFontFamily", "string", "appearance"),
        ("uiScale", "number", "appearance"),
        ("fontSmoothing", "boolean", "appearance"),
        ("theme", "string", "appearance"),
        ("executeMode", "string", "editor"),
        ("wordWrap", "boolean", "editor"),
        ("confirmDangerousSqlExecution", "boolean", "editor"),
        ("confirmUnsavedSqlClose", "boolean", "editor"),
        ("pageSize", "number", "data"),
    ];

    static readonly string[] CategoryOrder = ["appearance", "editor", "formatter", "navigation", "data", "shortcuts", "snippets", "other"];

    /// <summary>导出文件名 <c>dbx-settings-YYYY-MM-DD.json</c>（本地日期）。</summary>
    public static string BuildFilename(DateTime localDate) =>
        "dbx-settings-" + localDate.Year.ToString("0000") + "-" + localDate.Month.ToString("00") + "-" + localDate.Day.ToString("00") + ".json";

    /// <summary>
    /// 序列化设置文件（2 空格缩进）。顺序与 dbx 一致：<c>formatVersion, app, exportedAt, settings { editor, appearance }</c>；
    /// editor 的键按 dbx <c>EDITOR_SETTINGS_DRAFT_KEYS</c> 顺序写出（仅 DbDeck 持久化的键）。
    /// </summary>
    public static string Serialize(AppSettings settings, string? appVersion = null, DateTimeOffset? exportedAt = null)
    {
        var app = new JsonObject { ["name"] = AppName };
        if (!string.IsNullOrEmpty(appVersion)) app["version"] = appVersion;
        var editor = new JsonObject();
        foreach ((string key, _, _) in SupportedKeys)
        {
            switch (key)
            {
                case "fontFamily": editor[key] = settings.EditorFontFamily; break;
                case "fontSize": editor[key] = settings.FontSize; break;
                case "sqlLineHeight": editor[key] = settings.SqlLineHeight; break;
                case "tableFontFamily": editor[key] = settings.TableFontFamily; break;
                case "uiFontFamily": editor[key] = settings.UiFontFamily; break;
                case "uiScale": editor[key] = settings.UiScale; break;
                case "fontSmoothing": editor[key] = settings.FontSmoothing; break;
                case "theme": editor[key] = settings.EditorTheme; break;
                case "executeMode": editor[key] = settings.ExecuteMode; break;
                case "wordWrap": editor[key] = settings.WordWrap; break;
                case "confirmDangerousSqlExecution": editor[key] = settings.ConfirmDangerousSqlExecution; break;
                case "confirmUnsavedSqlClose": editor[key] = settings.ConfirmUnsavedSqlClose; break;
                case "pageSize": editor[key] = settings.DefaultPageSize; break;
            }
        }
        JsonObject root = new()
        {
            ["formatVersion"] = FormatVersion,
            ["app"] = app,
            ["exportedAt"] = IsoTimestamp(exportedAt ?? DateTimeOffset.UtcNow),
            ["settings"] = new JsonObject
            {
                ["editor"] = editor,
                ["appearance"] = new JsonObject { ["themeMode"] = settings.Theme },
            },
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>ISO-8601 UTC 时间戳（JS <c>Date#toISOString</c> 只在毫秒非零时输出 3 位小数）。</summary>
    static string IsoTimestamp(DateTimeOffset time)
    {
        DateTime utc = time.UtcDateTime;
        string basePart = utc.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        int ms = utc.Millisecond;
        return ms == 0 ? basePart + "Z" : basePart + "." + ms.ToString("000", System.Globalization.CultureInfo.InvariantCulture) + "Z";
    }

    /// <summary>解析导入文本；错误码、细节与校验顺序与 dbx 保持一致。</summary>
    public static SettingsTransferParseResult Parse(string text)
    {
        if (ExceedsSizeLimit(text)) return SettingsTransferParseResult.Fail(SettingsTransferErrors.TooLarge);

        JsonNode? parsed;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(text);
            parsed = JsonNode.Parse(text, nodeOptions: new JsonNodeOptions { PropertyNameCaseInsensitive = false });
        }
        catch (JsonException)
        {
            return SettingsTransferParseResult.Fail(SettingsTransferErrors.InvalidJson);
        }
        if (parsed is not JsonObject root) return SettingsTransferParseResult.Fail(SettingsTransferErrors.InvalidStructure);

        // formatVersion：必须是 JSON 数字、整数且等于 1。
        if (root["formatVersion"] is not JsonValue fv || fv.GetValueKind() != JsonValueKind.Number)
            return SettingsTransferParseResult.Fail(SettingsTransferErrors.UnsupportedVersion);
        double fvNumber = ReadNumber(fv);
        if (!double.IsFinite(fvNumber) || Math.Floor(fvNumber) != fvNumber || fvNumber != FormatVersion)
            return SettingsTransferParseResult.Fail(SettingsTransferErrors.UnsupportedVersion, FormatNumber(fvNumber));

        if (root["settings"] is not JsonObject settingsObj) return SettingsTransferParseResult.Fail(SettingsTransferErrors.InvalidStructure);
        bool hasEditor = settingsObj.TryGetPropertyValue("editor", out JsonNode? editorNode);
        if (hasEditor && editorNode is not JsonObject) return SettingsTransferParseResult.Fail(SettingsTransferErrors.InvalidStructure);
        bool hasAppearance = settingsObj.TryGetPropertyValue("appearance", out JsonNode? appearanceNode);
        if (hasAppearance && appearanceNode is not JsonObject) return SettingsTransferParseResult.Fail(SettingsTransferErrors.InvalidStructure);
        JsonObject? editor = editorNode as JsonObject;
        JsonObject? appearance = appearanceNode as JsonObject;

        // appearance.themeMode：只接受三个规范值，否则直接 invalid-fields。
        string? themeMode = null;
        if (appearance is not null && appearance.TryGetPropertyValue("themeMode", out JsonNode? tmNode))
        {
            if (tmNode is JsonValue tmv && tmv.GetValueKind() == JsonValueKind.String && tmv.GetValue<string>() is "light" or "dark" or "system")
                themeMode = tmv.GetValue<string>();
            else
                return SettingsTransferParseResult.Fail(SettingsTransferErrors.InvalidFields, "appearance.themeMode");
        }

        JsonObject editorObject = editor ?? new JsonObject();
        // EDITOR_SETTINGS_DRAFT_KEYS 过滤：只取白名单中出现的键（按 dbx 草稿键顺序）。
        List<string> presentKeys = DraftKeyOrder.Where(k => editorObject.ContainsKey(k)).ToList();
        if (presentKeys.Count == 0 && themeMode is null) return SettingsTransferParseResult.Fail(SettingsTransferErrors.EmptySettings);

        // 原始 JSON 类型校验。
        List<string> invalidKeys = [];
        foreach (string key in presentKeys)
        {
            JsonNode? raw = editorObject[key];
            if (JsonKindOf(raw) != ExpectedKind(key))
            {
                invalidKeys.Add(key);
                continue;
            }
        }
        if (invalidKeys.Count > 0) return SettingsTransferParseResult.Fail(SettingsTransferErrors.InvalidFields, string.Join(", ", invalidKeys.Take(5)));

        // 归一化回环校验：用与存储层相同的归一化函数处理每个出现键。直通字段（number/boolean，归一化器原样保留）
        // 只做域校验；其余字段标量必须与归一化结果完全一致（dbx：Number.isInteger / value >= MIN 等、!== 比较）。
        foreach (string key in presentKeys)
        {
            JsonNode? raw = editorObject[key];
            JsonNode? normalized = NormalizeValue(key, raw);
            if (normalized is null || JsonKindOf(normalized) != JsonKindOf(raw))
            {
                invalidKeys.Add(key);
                continue;
            }
            // 归一化结果以原始 JSON 文本重建节点后再比较：JsonValue.Create 产出的 CLR 值类型与
            // JsonNode.Parse 解析出的 JsonElement 不同，直接标量比较会误判（dbx 用 JS 标量 === 比较）。
            normalized = JsonNode.Parse(normalized.ToJsonString())!;
            bool isPassThrough = key is "fontSize" or "fontSmoothing" or "wordWrap" or "confirmDangerousSqlExecution" or "confirmUnsavedSqlClose" or "pageSize";
            // dbx: 标量字段一律要求 typeof raw === typeof value && value === raw（pageSize 不在直通校验器里，
            // 超上限被截断、小数被 floor 都会因与原值不一致而被拒绝）。直通布尔字段由归一化器原样保留，回环自然通过。
            if (isPassThrough && DomainValidator(key, raw!) is false)
            {
                invalidKeys.Add(key);
            }
            else if (!ScalarEquals(raw!, normalized))
            {
                invalidKeys.Add(key);
            }
        }
        if (invalidKeys.Count > 0) return SettingsTransferParseResult.Fail(SettingsTransferErrors.InvalidFields, string.Join(", ", invalidKeys.Take(5)));

        // 汇总类别并生成 AppSettings。
        SortedSet<string> categories = [];
        foreach (string key in presentKeys) categories.Add(CategoryOf(key));
        if (themeMode is not null) categories.Add("appearance");
        List<string> sortedCategories = CategoryOrder.Where(categories.Contains).ToList();

        string? appVersion = ReadAppVersion(root);
        string? exportedAt = root["exportedAt"] is JsonValue ev && ev.GetValueKind() == JsonValueKind.String && ev.GetValue<string>().Length > 0
            ? ev.GetValue<string>()
            : null;

        return new SettingsTransferParseResult
        {
            Ok = true,
            AppVersion = appVersion,
            ExportedAt = exportedAt,
            Categories = sortedCategories,
            Settings = ApplyTo(new AppSettings { Theme = themeMode ?? "system" }, editorObject, presentKeys),
            ImportedKeys = presentKeys,
            ThemeMode = themeMode,
        };
    }

    /// <summary>dbx <c>EDITOR_SETTINGS_DRAFT_KEYS</c> 中 DbDeck 持久化的键顺序（与 <see cref="SupportedKeys"/> 一致）。</summary>
    static readonly string[] DraftKeyOrder = SupportedKeys.Select(k => k.Key).ToArray();

    static string CategoryOf(string key) => SupportedKeys.First(k => k.Key == key).Category;

    static string ExpectedKind(string key) => SupportedKeys.First(k => k.Key == key).Kind;

    static string? ReadAppVersion(JsonObject root)
    {
        if (root["app"] is JsonObject app && app["version"] is JsonValue v && v.GetValueKind() == JsonValueKind.String)
        {
            string trimmed = v.GetValue<string>().Trim();
            return trimmed.Length > 0 ? trimmed : null;
        }
        return null;
    }

    static bool ExceedsSizeLimit(string text)
    {
        if (text.Length > MaxFileBytes) return true;
        if (text.Length * 3 <= MaxFileBytes) return false;
        return Encoding.UTF8.GetByteCount(text) > MaxFileBytes;
    }

    static string JsonKindOf(JsonNode? node) => node switch
    {
        null => "null",
        JsonArray => "array",
        JsonObject => "object",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => "null",
        },
        _ => "undefined",
    };

    static double ReadNumber(JsonValue v) => v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out double d) ? d : double.NaN;

    static string FormatNumber(double v) => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    static bool ScalarEquals(JsonNode raw, JsonNode normalized)
    {
        if (raw is not JsonValue rv || normalized is not JsonValue nv) return false;
        return rv.GetValueKind() switch
        {
            JsonValueKind.String => nv.GetValueKind() == JsonValueKind.String && rv.GetValue<string>() == nv.GetValue<string>(),
            JsonValueKind.True or JsonValueKind.False => nv.GetValueKind() == rv.GetValueKind() && rv.GetValue<bool>() == nv.GetValue<bool>(),
            JsonValueKind.Number => nv.GetValueKind() == JsonValueKind.Number && ReadNumber(rv) == ReadNumber(nv),
            _ => false,
        };
    }

    // ---- 归一化函数（与 dbx settingsStore.normalizeEditorSettings 用到的 helper 逐项一致）----

    static string NormalizeFontFamily(string value, string fallback, bool migrateMonoPresets)
    {
        string trimmed = value.Trim();
        if (trimmed.Length == 0) return fallback;
        if (migrateMonoPresets && AppFonts.LegacyPresetFontMap.TryGetValue(trimmed, out string? migrated)) return migrated;
        return trimmed;
    }

    static string NormalizeProportionalFontFamily(string value, string fallback)
    {
        string normalized = NormalizeFontFamily(value, fallback, migrateMonoPresets: false);
        return AppFonts.LegacyProportionalFontMap.TryGetValue(normalized, out string? migrated) ? migrated : normalized;
    }

    static double NormalizeSqlEditorLineHeight(double value)
    {
        // dbx: Math.min(2.4, Math.max(1.2, Math.round(value * 10) / 10))
        double rounded = Math.Floor(value * 10 + 0.5) / 10;
        return Math.Min(MaxLineHeight, Math.Max(MinLineHeight, rounded));
    }

    static int NormalizeResultPageSize(JsonNode raw)
    {
        // dbx normalizeResultPageSize：Number(value)，非有限数 → 100，floor 后 <1 → 100，上限 1_000_000。
        double parsed = raw.GetValueKind() == JsonValueKind.Number ? ReadNumber((JsonValue)raw) : (raw.GetValueKind() == JsonValueKind.String && double.TryParse(((JsonValue)raw).GetValue<string>(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double sv) ? sv : double.NaN);
        if (!double.IsFinite(parsed)) return 100;
        double rounded = Math.Floor(parsed);
        if (rounded < MinPageSize) return 100;
        return (int)Math.Min(rounded, MaxPageSize);
    }

    static JsonNode? NormalizeValue(string key, JsonNode? raw)
    {
        switch (key)
        {
            case "fontFamily":
                return JsonValue.Create(NormalizeFontFamily(raw!.GetValue<string>(), AppFonts.DefaultMonoFontFamily, migrateMonoPresets: true));
            case "fontSize":
                // dbx: settings.fontSize ?? DEFAULT → 归一化器原样保留数值，由校验域兜底。
                return JsonValue.Create(ReadNumber((JsonValue)raw!));
            case "sqlLineHeight":
                return JsonValue.Create(NormalizeSqlEditorLineHeight(ReadNumber((JsonValue)raw!)));
            case "tableFontFamily":
                return JsonValue.Create(NormalizeProportionalFontFamily(raw!.GetValue<string>(), AppFonts.DefaultDataGridFontFamily));
            case "uiFontFamily":
                return JsonValue.Create(NormalizeProportionalFontFamily(raw!.GetValue<string>(), AppFonts.DefaultUiFontFamily));
            case "uiScale":
                return JsonValue.Create(AppLocales.NormalizeUiScale(ReadNumber((JsonValue)raw!)));
            case "fontSmoothing":
                // dbx: settings.fontSmoothing === true
                return JsonValue.Create(raw!.GetValueKind() == JsonValueKind.True);
            case "theme":
                return JsonValue.Create(EditorThemeValues.Contains(raw!.GetValue<string>()) ? raw.GetValue<string>() : DefaultEditorTheme);
            case "executeMode":
            {
                // dbx: probe 以 DEFAULT_EDITOR_SETTINGS 为底（executeModeDefaultVersion = 当前版本），
                // hasCurrentExecuteModeDefault 为真，因此 "all" 与 "current" 都原样保留；其余值回落默认 "current"。
                string v = raw!.GetValue<string>();
                return JsonValue.Create(v is "all" or "current" ? v : "current");
            }
            case "wordWrap":
                // dbx: settings.wordWrap ?? DEFAULT —— 原样保留（类型已校验为 boolean）。
                return JsonValue.Create(raw!.GetValueKind() == JsonValueKind.True);
            case "confirmDangerousSqlExecution":
            case "confirmUnsavedSqlClose":
                return JsonValue.Create(raw!.GetValueKind() == JsonValueKind.True);
            case "pageSize":
            {
                int normalized = NormalizeResultPageSize(raw!);
                return JsonValue.Create(normalized);
            }
            default:
                return null;
        }
    }

    static AppSettings ApplyTo(AppSettings settings, JsonObject editor, List<string> present)
    {
        AppSettings s = settings;
        foreach (string key in present)
        {
            JsonNode? n = editor[key];
            switch (key)
            {
                case "fontFamily": s = s with { EditorFontFamily = NormalizeFontFamily(n!.GetValue<string>(), AppFonts.DefaultMonoFontFamily, migrateMonoPresets: true) }; break;
                case "fontSize": s = s with { FontSize = ReadNumber((JsonValue)n!) }; break;
                case "sqlLineHeight": s = s with { SqlLineHeight = NormalizeSqlEditorLineHeight(ReadNumber((JsonValue)n!)) }; break;
                case "tableFontFamily": s = s with { TableFontFamily = NormalizeProportionalFontFamily(n!.GetValue<string>(), AppFonts.DefaultDataGridFontFamily) }; break;
                case "uiFontFamily": s = s with { UiFontFamily = NormalizeProportionalFontFamily(n!.GetValue<string>(), AppFonts.DefaultUiFontFamily) }; break;
                case "uiScale": s = s with { UiScale = AppLocales.NormalizeUiScale(ReadNumber((JsonValue)n!)) }; break;
                case "fontSmoothing": s = s with { FontSmoothing = n!.GetValueKind() == JsonValueKind.True }; break;
                case "theme": s = s with { EditorTheme = n!.GetValue<string>() }; break;
                case "executeMode": s = s with { ExecuteMode = n!.GetValue<string>() }; break;
                case "wordWrap": s = s with { WordWrap = n!.GetValueKind() == JsonValueKind.True }; break;
                case "confirmDangerousSqlExecution": s = s with { ConfirmDangerousSqlExecution = n!.GetValueKind() == JsonValueKind.True }; break;
                case "confirmUnsavedSqlClose": s = s with { ConfirmUnsavedSqlClose = n!.GetValueKind() == JsonValueKind.True }; break;
                case "pageSize": s = s with { DefaultPageSize = NormalizeResultPageSize(n!) }; break;
            }
        }
        return s;
    }

    /// <summary>fontSize 额外域校验（dbx <c>PASS_THROUGH_FIELD_VALIDATORS.fontSize</c>：10..24）。返回 null 表示通过。</summary>
    public static string? ValidateImportedFontSize(double fontSize) =>
        double.IsFinite(fontSize) && fontSize >= MinFontSize && fontSize <= MaxFontSize ? null : "fontSize";

    /// <summary>
    /// 直通字段的域校验（dbx <c>PASS_THROUGH_FIELD_VALIDATORS</c> 中适用于已持久化键的部分），对原始值执行。
    /// 返回 false 拒绝，true 通过，null 表示该键不在此列。
    /// </summary>
    static bool? DomainValidator(string key, JsonNode raw) => key switch
    {
        "fontSize" => IsFiniteNumber(raw) && ReadNumber((JsonValue)raw) >= MinFontSize && ReadNumber((JsonValue)raw) <= MaxFontSize,
        "fontSmoothing" or "wordWrap" or "confirmDangerousSqlExecution" or "confirmUnsavedSqlClose" =>
            raw.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        // dbx: typeof value === "number" && Number.isInteger(value) && value >= 1（pageSize 的实际存储值）
        "pageSize" => IsFiniteNumber(raw) && Math.Floor(ReadNumber((JsonValue)raw)) == ReadNumber((JsonValue)raw) && ReadNumber((JsonValue)raw) >= MinPageSize,
        _ => null,
    };

    static bool IsFiniteNumber(JsonNode raw) => raw.GetValueKind() == JsonValueKind.Number && double.IsFinite(ReadNumber((JsonValue)raw));
}
