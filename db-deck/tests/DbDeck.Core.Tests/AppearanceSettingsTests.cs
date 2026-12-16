using System.Text.Json;
using DbDeck.Core.Models;
using DbDeck.Core.Persistence;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.Core.Tests;

public sealed class AppearanceSettingsTests
{
    // ---- AppTheme ----

    [Theory]
    [InlineData(null, "large")]
    [InlineData("", "large")]
    [InlineData("invalid", "large")]
    [InlineData("none", "none")]
    [InlineData("small", "small")]
    [InlineData("large", "large")]
    public void Corner_style_normalizes_like_dbx(string? value, string expected) =>
        Assert.Equal(expected, AppTheme.NormalizeAppCornerStyle(value));

    [Theory]
    [InlineData("soft-light", "light")]
    [InlineData("soft-dark", "dark")]
    [InlineData("soft-system", "system")]
    [InlineData("dark", "dark")]
    [InlineData("light", "light")]
    [InlineData("system", "system")]
    [InlineData("other", "light")]
    [InlineData(null, "light")]
    public void Theme_mode_normalizes_like_dbx(string? value, string expected) =>
        Assert.Equal(expected, AppTheme.NormalizeAppThemeMode(value));

    [Fact]
    public void Palettes_match_dbx_list_and_keep_order()
    {
        Assert.Equal(14, AppTheme.Palettes.Count);
        Assert.Equal(
            ["pearl", "mist", "graphite", "cobalt", "sage", "amber", "blush", "vscode", "idea", "xcode", "jetbrains", "cursor", "claude", "custom"],
            AppTheme.Palettes.Select(p => p.Value));
        Assert.Null(AppTheme.Palettes[0].ClassName);
        Assert.Equal("theme-soft", AppTheme.GetAppThemePaletteClass("mist"));
        Assert.Equal("theme-claude", AppTheme.GetAppThemePaletteClass("claude"));
        Assert.Null(AppTheme.GetAppThemePaletteClass("custom"));
        Assert.Equal("pearl", AppTheme.NormalizeAppThemePalette("nope"));
        Assert.Equal("cobalt", AppTheme.NormalizeAppThemePalette("cobalt"));
    }

    [Fact]
    public void Custom_ui_colors_defaults_and_normalization()
    {
        Assert.Equal("#ffffff", AppTheme.DefaultCustomUiColors.Background);
        Assert.Equal("#0a0a0a", AppTheme.DefaultCustomUiColors.Foreground);
        Assert.Equal("#171717", AppTheme.DefaultCustomUiColors.Primary);
        Assert.Equal("#e5e5e5", AppTheme.DefaultCustomUiColors.Border);
        Assert.Equal("#fafafa", AppTheme.DefaultCustomUiColors.Sidebar);
        Assert.Equal("#131416", AppCustomUiColors.DarkDefault.Background);
        Assert.Equal("#d7d7db", AppCustomUiColors.DarkDefault.Foreground);
        Assert.Equal("#d0d0d6", AppCustomUiColors.DarkDefault.Primary);
        Assert.Equal("#6e6e72", AppCustomUiColors.DarkDefault.Border);
        Assert.Equal("#19191c", AppCustomUiColors.DarkDefault.Sidebar);

        AppCustomUiColors fixedColors = AppTheme.NormalizeAppCustomUiColors(new AppCustomUiColors { Background = "bad", Primary = "#112233" });
        Assert.Equal("#ffffff", fixedColors.Background);
        Assert.Equal("#112233", fixedColors.Primary);
        Assert.Equal(AppCustomUiColors.LightDefault, AppTheme.NormalizeAppCustomUiColors(null));

        Assert.Equal("light", AppTheme.CustomUiAppearance(AppTheme.DefaultCustomUiColors));
        Assert.Equal("dark", AppTheme.CustomUiAppearance(AppCustomUiColors.DarkDefault));
    }

    [Fact]
    public void Custom_ui_color_value_and_derivation()
    {
        AppCustomUiColorValuePair v = AppTheme.AppCustomUiColorValue("#171717");
        Assert.Equal("rgb(23 23 23)", v.Color);
        Assert.Equal("23, 23, 23", v.RgbTriplet);

        // mixHex(a, b, weight) = a + (b - a) * weight：白 → 黑 3% 得 255 * 0.97 = 247.35 → 247。
        Assert.Equal("rgb(247 247 247)", AppTheme.MixHex("#ffffff", "#000000", 0.03));
        Assert.Equal("rgb(240 240 240)", AppTheme.MixHex("#ffffff", "#000000", 0.06));
        Assert.Equal("rgb(224 224 224)", AppTheme.MixHex("#ffffff", "#000000", 0.12));
        // 255 + (10 - 255) * 0.03 = 247.65 → 248
        Assert.Equal("rgb(248 248 248)", AppTheme.MixHex("#ffffff", "#0a0a0a", 0.03));
        Assert.Equal("#ffffff", AppTheme.ReadableTextOn("#171717"));
        Assert.Equal("#0a0a0a", AppTheme.ReadableTextOn("#fafafa"));

        Dictionary<string, string> derived = AppTheme.DeriveCustomUiColors(AppTheme.DefaultCustomUiColors);
        Assert.Equal(AppTheme.CustomUiDerivedVarNames.Count, derived.Count);
        Assert.All(AppTheme.CustomUiDerivedVarNames, name => Assert.True(derived.ContainsKey(name), name));
        // 默认背景 #ffffff 与前景 #0a0a0a 混合 3% → rgb(248 248 248)
        Assert.Equal("rgb(248 248 248)", derived["--card"]);
        Assert.Equal("rgb(248 248 248)", derived["--popover"]);
        Assert.Equal("rgb(10 10 10)", derived["--card-foreground"]);
        Assert.Equal("rgb(255 255 255)", derived["--primary-foreground"]);
        Assert.Equal("rgb(255 255 255)", derived["--dbx-content"]);

        string css = AppTheme.BuildCustomUiCssText(AppTheme.DefaultCustomUiColors);
        Assert.Contains("--background: rgb(255 255 255);", css);
        Assert.Contains("--primary: rgb(23 23 23); --dbx-primary-rgb: 23, 23, 23;", css);
        Assert.Contains("--dbx-sidebar-header:", css);
    }

    [Fact]
    public void Theme_mode_resolution()
    {
        Assert.Equal("dark", AppTheme.ResolveAppThemeAppearance("system", systemPrefersDark: true));
        Assert.Equal("light", AppTheme.ResolveAppThemeAppearance("system", systemPrefersDark: false));
        Assert.Equal("dark", AppTheme.ResolveAppThemeAppearance("dark", systemPrefersDark: false));
        Assert.Equal("light", AppTheme.ResolveAppThemeAppearance("light", systemPrefersDark: true));
    }

    // ---- AppFonts ----

    [Fact]
    public void Font_family_helpers_match_dbx()
    {
        Assert.Equal("Fira Code", AppFonts.DisplayFontFamily(AppFonts.DefaultMonoFontFamily));
        Assert.Equal("JetBrains Mono", AppFonts.DisplayFontFamily("'JetBrains Mono', 'Fira Code', 'Fira Code', 'Cascadia Code', 'Cascadia Mono', 'JetBrains Mono', ui-monospace, SFMono-Regular, \"SF Mono\", Menlo, Consolas, monospace, \"PingFang SC\", \"Hiragino Sans GB\", \"Microsoft YaHei\""));
        // 旧版预设值：映射到 System Monospace 的旧值显示 "System Monospace"（dbx 的 label 查找语义），映射到预设的显示预设标签
        Assert.Equal("System Monospace", AppFonts.DisplayFontFamily("monospace"));
        Assert.Equal("Fira Code", AppFonts.DisplayFontFamily("'Fira Code', 'Cascadia Code', 'Cascadia Mono', 'JetBrains Mono', monospace"));
        Assert.Equal("JetBrains Mono", AppFonts.DisplayFontFamily("'JetBrains Mono', 'Fira Code', monospace"));
        Assert.Equal("System Monospace", AppFonts.DisplayFontFamily(AppFonts.DefaultMonoFallbackFonts));
        Assert.True(AppFonts.IsPresetFontFamily(AppFonts.DefaultMonoFontFamily));
        Assert.True(AppFonts.IsPresetFontFamily("'JetBrains Mono', 'Fira Code', monospace"));
        Assert.False(AppFonts.IsPresetFontFamily("'Consolas', 'Courier New', monospaceX"));

        Assert.Equal("My Font", AppFonts.ReadableFontFamily("'My Font', monospace"));
        Assert.Equal("My Font", AppFonts.ReadableFontFamily("\"My Font\", sans-serif"));
        Assert.Equal("'My Font', ui-monospace, SFMono-Regular, \"SF Mono\", Menlo, Consolas, monospace, \"PingFang SC\", \"Hiragino Sans GB\", \"Microsoft YaHei\"", AppFonts.NormalizeCustomFontFamilyInput(" My Font "));
        Assert.Equal("A, B", AppFonts.NormalizeCustomFontFamilyInput("A, B"));

        IReadOnlyList<string> options = AppFonts.BuildFontFamilyOptions(["Consolas"], ["custom-value"]);
        Assert.Equal(7 + 1 + 1, options.Count);
        Assert.Equal(options.Count, options.Distinct().Count());
        Assert.Equal("'Consolas', " + AppFonts.DefaultMonoFallbackFonts, options[7]);
        Assert.Equal("custom-value", options[8]);

        IReadOnlyList<string> ui = AppFonts.BuildUiFontOptions(["Consolas"], null);
        Assert.Equal(AppFonts.SystemUiFontFamily, ui[0]);
        Assert.Equal(AppFonts.DefaultUiFontFamily, ui[1]);
        Assert.Contains("Consolas", ui.Select(v => AppFonts.ReadableFontFamily(v)));

        Assert.Equal("系统默认", AppFonts.DisplayUiFontFamily(AppFonts.SystemUiFontFamily, "系统默认", "应用默认"));
        Assert.Equal("应用默认", AppFonts.DisplayUiFontFamily(AppFonts.DefaultUiFontFamily, "系统默认", "应用默认"));
        Assert.Equal("Inter", AppFonts.DisplayUiFontFamily("Inter, sans-serif", "系统默认", "应用默认"));

        Assert.Equal(AppFonts.DefaultDataGridFontFamily, AppFonts.BuildTableFontOptions([], null)[0]);
    }

    // ---- AppLocales ----

    [Fact]
    public void Locale_options_and_ui_scale()
    {
        Assert.Equal(15, AppLocales.LocaleOptions.Count);
        Assert.Equal("en", AppLocales.LocaleOptions[0].Value);
        Assert.Equal("zh-TW", AppLocales.LocaleOptions[^1].Value);
        Assert.Null(AppLocales.LocaleOptions[^1].FlagIcon);
        Assert.Equal("繁", AppLocales.LocaleOptions[^1].Flag);
        Assert.Equal(14, AppLocales.LocaleOptions.Count(o => o.FlagIcon is not null));
        Assert.Equal(["0.75", "0.9", "0.95", "1", "1.05", "1.1", "1.15", "1.2", "1.25", "1.5", "1.75"],
            AppLocales.UiScaleOptions.Select(v => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)));

        Assert.Equal(1, AppLocales.NormalizeUiScale(double.NaN));
        Assert.Equal(1, AppLocales.NormalizeUiScale(double.PositiveInfinity));
        Assert.Equal(0.7, AppLocales.NormalizeUiScale(0.1));
        Assert.Equal(2, AppLocales.NormalizeUiScale(9));
        Assert.Equal(1.25, AppLocales.NormalizeUiScale(1.254));
        Assert.Equal(1.26, AppLocales.NormalizeUiScale(1.2551));
    }

    [Fact]
    public void Shortcut_registry_has_unique_ids_and_known_scopes()
    {
        Assert.Equal(128, ShortcutRegistry.Definitions.Count);
        Assert.Equal(128, ShortcutRegistry.Definitions.Select(d => d.Id).Distinct().Count());
        Assert.All(ShortcutRegistry.Definitions, d => Assert.Contains(d.Scope, ShortcutRegistry.Scopes));
        ShortcutDefinition exec = ShortcutRegistry.Definitions.First(d => d.Id == "executeSql");
        Assert.Equal("editor", exec.Scope);
        Assert.Equal("Mod+Enter", exec.DefaultShortcut);
        Assert.Equal("Mod+Enter", ShortcutRegistry.Defaults()["executeSql"]);
    }

    // ---- SettingsTransfer ----

    static string FileWith(string editorJson, string extra = "") =>
        "{\"formatVersion\":1,\"app\":{\"name\":\"dbx\",\"version\":\"1.2.3\"},\"exportedAt\":\"2026-09-06T00:00:00.000Z\",\"settings\":{\"editor\":" + editorJson + "}" + extra + "}";

    [Fact]
    public void Parse_error_codes_follow_dbx_order()
    {
        Assert.Equal(SettingsTransferErrors.InvalidJson, SettingsTransfer.Parse("{").Reason);
        Assert.Equal(SettingsTransferErrors.InvalidStructure, SettingsTransfer.Parse("[]").Reason);
        Assert.Equal(SettingsTransferErrors.InvalidStructure, SettingsTransfer.Parse("\"x\"").Reason);

        SettingsTransferParseResult noVersion = SettingsTransfer.Parse("{\"settings\":{\"editor\":{\"fontSize\":13}}}");
        Assert.Equal(SettingsTransferErrors.UnsupportedVersion, noVersion.Reason);
        Assert.Null(noVersion.Detail);

        SettingsTransferParseResult version2 = SettingsTransfer.Parse("{\"formatVersion\":2,\"settings\":{\"editor\":{\"fontSize\":13}}}");
        Assert.Equal(SettingsTransferErrors.UnsupportedVersion, version2.Reason);
        Assert.Equal("2", version2.Detail);

        SettingsTransferParseResult versionFraction = SettingsTransfer.Parse("{\"formatVersion\":1.5,\"settings\":{\"editor\":{\"fontSize\":13}}}");
        Assert.Equal(SettingsTransferErrors.UnsupportedVersion, versionFraction.Reason);
        Assert.Equal("1.5", versionFraction.Detail);

        SettingsTransferParseResult versionString = SettingsTransfer.Parse("{\"formatVersion\":\"1\",\"settings\":{\"editor\":{\"fontSize\":13}}}");
        Assert.Equal(SettingsTransferErrors.UnsupportedVersion, versionString.Reason);
        Assert.Null(versionString.Detail);

        Assert.Equal(SettingsTransferErrors.InvalidStructure, SettingsTransfer.Parse("{\"formatVersion\":1}").Reason);
        Assert.Equal(SettingsTransferErrors.InvalidStructure, SettingsTransfer.Parse("{\"formatVersion\":1,\"settings\":{\"editor\":[]}}").Reason);
        Assert.Equal(SettingsTransferErrors.InvalidStructure, SettingsTransfer.Parse("{\"formatVersion\":1,\"settings\":{\"editor\":null}}").Reason);
        Assert.Equal(SettingsTransferErrors.InvalidStructure, SettingsTransfer.Parse("{\"formatVersion\":1,\"settings\":{\"editor\":{\"fontSize\":13},\"appearance\":\"dark\"}}").Reason);

        SettingsTransferParseResult badTheme = SettingsTransfer.Parse("{\"formatVersion\":1,\"settings\":{\"appearance\":{\"themeMode\":\"soft-dark\"}}}");
        Assert.Equal(SettingsTransferErrors.InvalidFields, badTheme.Reason);
        Assert.Equal("appearance.themeMode", badTheme.Detail);

        Assert.Equal(SettingsTransferErrors.EmptySettings, SettingsTransfer.Parse("{\"formatVersion\":1,\"settings\":{}}").Reason);
        Assert.Equal(SettingsTransferErrors.EmptySettings, SettingsTransfer.Parse("{\"formatVersion\":1,\"settings\":{\"editor\":{}}}").Reason);
        Assert.Equal(SettingsTransferErrors.EmptySettings, SettingsTransfer.Parse("{\"formatVersion\":1,\"settings\":{\"editor\":{\"unknownKey\":true}}}").Reason);

        string tooLarge = new string(' ', SettingsTransfer.MaxFileBytes + 1);
        Assert.Equal(SettingsTransferErrors.TooLarge, SettingsTransfer.Parse(tooLarge).Reason);
    }

    [Fact]
    public void Parse_validates_raw_kinds_and_round_trip_values()
    {
        SettingsTransferParseResult kind = SettingsTransfer.Parse(FileWith("{\"fontSize\":\"13\",\"wordWrap\":\"true\",\"theme\":1}"));
        Assert.Equal(SettingsTransferErrors.InvalidFields, kind.Reason);
        Assert.Equal("fontSize, theme, wordWrap", kind.Detail);

        SettingsTransferParseResult roundTrip = SettingsTransfer.Parse(FileWith("{\"fontSize\":9,\"sqlLineHeight\":1.66,\"uiScale\":1.234,\"theme\":\"nope\",\"fontFamily\":\"monospace\"}"));
        Assert.Equal(SettingsTransferErrors.InvalidFields, roundTrip.Reason);
        Assert.Equal("fontFamily, fontSize, sqlLineHeight, uiScale, theme", roundTrip.Detail);
        // fontFamily 的旧版预设会被迁移成新默认值，与原始值不一致 → 拒绝
        SettingsTransferParseResult legacy = SettingsTransfer.Parse(FileWith("{\"fontFamily\":\"monospace\"}"));
        Assert.Equal(SettingsTransferErrors.InvalidFields, legacy.Reason);
        Assert.Equal("fontFamily", legacy.Detail);

        SettingsTransferParseResult six = SettingsTransfer.Parse(FileWith("{\"fontSize\":30,\"sqlLineHeight\":5,\"uiScale\":5,\"theme\":\"nope\",\"executeMode\":\"all\",\"pageSize\":0}"));
        Assert.Equal(SettingsTransferErrors.InvalidFields, six.Reason);
        // executeMode "all" 合法；其余 5 个无效字段按 dbx 草稿键顺序排列（uiScale 在 theme 之前）
        Assert.Equal("fontSize, sqlLineHeight, uiScale, theme, pageSize", six.Detail);

        // pageSize 直通整数域校验：负数 / 小数 / 超过上限被拒绝；1 与 1_000_000 接受
        Assert.Equal("pageSize", SettingsTransfer.Parse(FileWith("{\"pageSize\":-1}")).Detail);
        // 小数被归一化器 floor 成不同值 → 回环不一致
        Assert.Equal("pageSize", SettingsTransfer.Parse(FileWith("{\"pageSize\":10.5}")).Detail);
        // 0.5 经 Number()/floor 后 < 1 回退 100，与原始值不一致 → 拒绝
        Assert.Equal("pageSize", SettingsTransfer.Parse(FileWith("{\"pageSize\":0.5}")).Detail);
        Assert.Equal("pageSize", SettingsTransfer.Parse(FileWith("{\"pageSize\":1000001}")).Detail);
        Assert.True(SettingsTransfer.Parse(FileWith("{\"pageSize\":1}")).Ok);
        Assert.True(SettingsTransfer.Parse(FileWith("{\"pageSize\":1000000}")).Ok);
        // dbx 导入探针以默认设置（executeModeDefaultVersion 为当前版本）为底，"all"/"current" 原样保留；未知值回落默认后回环失败 → 拒绝
        SettingsTransferParseResult executeAll = SettingsTransfer.Parse(FileWith("{\"executeMode\":\"all\"}"));
        Assert.True(executeAll.Ok);
        Assert.Equal("all", executeAll.Settings.ExecuteMode);
        SettingsTransferParseResult executeBad = SettingsTransfer.Parse(FileWith("{\"executeMode\":\"single\"}"));
        Assert.Equal(SettingsTransferErrors.InvalidFields, executeBad.Reason);
        Assert.Equal("executeMode", executeBad.Detail);

        // 旧版预设 "'JetBrains Mono', 'Fira Code', monospace" 会被迁移为新值，与原始值不一致 → 需写规范化后的值（空串 tableFontFamily 归一为默认值同样需写出结果）
        SettingsTransferParseResult ok = SettingsTransfer.Parse(FileWith("{\"fontSize\":14,\"sqlLineHeight\":1.8,\"uiScale\":1.25,\"theme\":\"nord\",\"executeMode\":\"current\",\"pageSize\":500,\"wordWrap\":true,\"fontSmoothing\":true,\"confirmDangerousSqlExecution\":false,\"confirmUnsavedSqlClose\":false,\"uiFontFamily\":\"Inter\",\"tableFontFamily\":\"" + AppFonts.DefaultDataGridFontFamily.Replace("\"", "\\\"") + "\",\"fontFamily\":\"" + AppFonts.DefaultMonoFontFamily.Replace("\"", "\\\"") + "\"}"));
        Assert.True(ok.Ok);
        Assert.Equal("1.2.3", ok.AppVersion);
        Assert.Equal("2026-09-06T00:00:00.000Z", ok.ExportedAt);
        Assert.Equal(["appearance", "editor", "data"], ok.Categories);
        Assert.Equal(14, ok.Settings.FontSize);
        Assert.Equal(1.8, ok.Settings.SqlLineHeight);
        Assert.Equal(1.25, ok.Settings.UiScale);
        Assert.Equal("nord", ok.Settings.EditorTheme);
        Assert.Equal("current", ok.Settings.ExecuteMode);
        Assert.Equal(500, ok.Settings.DefaultPageSize);
        Assert.True(ok.Settings.WordWrap);
        Assert.True(ok.Settings.FontSmoothing);
        Assert.False(ok.Settings.ConfirmDangerousSqlExecution);
        Assert.False(ok.Settings.ConfirmUnsavedSqlClose);
        Assert.Equal(AppFonts.DefaultMonoFontFamily, ok.Settings.EditorFontFamily);
        Assert.Equal("Inter", ok.Settings.UiFontFamily);
        Assert.Equal(AppFonts.DefaultDataGridFontFamily, ok.Settings.TableFontFamily);
        Assert.Equal("system", ok.Settings.Theme);
    }

    [Fact]
    public void Parse_appearance_only_theme_mode()
    {
        SettingsTransferParseResult r = SettingsTransfer.Parse("{\"formatVersion\":1,\"settings\":{\"appearance\":{\"themeMode\":\"dark\"}}}");
        Assert.True(r.Ok);
        Assert.Equal("dark", r.ThemeMode);
        Assert.Equal("dark", r.Settings.Theme);
        Assert.Equal(["appearance"], r.Categories);
        Assert.Empty(r.ImportedKeys);
    }

    [Fact]
    public void Serialize_produces_dbx_shape_and_round_trips()
    {
        var settings = new AppSettings
        {
            Theme = "dark",
            FontSize = 15,
            SqlLineHeight = 1.4,
            EditorTheme = "one-dark",
            ExecuteMode = "current",
            WordWrap = true,
            ConfirmDangerousSqlExecution = false,
            ConfirmUnsavedSqlClose = true,
            DefaultPageSize = 500,
            UiScale = 1.1,
            FontSmoothing = true,
            UiFontFamily = "Inter",
            TableFontFamily = AppFonts.DefaultDataGridFontFamily,
            EditorFontFamily = AppFonts.DefaultMonoFontFamily,
        };
        string json = SettingsTransfer.Serialize(settings, "0.9.1", new DateTimeOffset(2026, 9, 6, 0, 0, 0, TimeSpan.Zero));
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        Assert.Equal(["formatVersion", "app", "exportedAt", "settings"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(1, root.GetProperty("formatVersion").GetInt32());
        Assert.Equal("dbx", root.GetProperty("app").GetProperty("name").GetString());
        Assert.Equal("0.9.1", root.GetProperty("app").GetProperty("version").GetString());
        Assert.Equal("2026-09-06T00:00:00Z", root.GetProperty("exportedAt").GetString());
        JsonElement editor = root.GetProperty("settings").GetProperty("editor");
        Assert.Equal(
            ["fontFamily", "fontSize", "sqlLineHeight", "tableFontFamily", "uiFontFamily", "uiScale", "fontSmoothing", "theme", "executeMode", "wordWrap", "confirmDangerousSqlExecution", "confirmUnsavedSqlClose", "pageSize"],
            editor.EnumerateObject().Select(p => p.Name));
        Assert.Equal("one-dark", editor.GetProperty("theme").GetString());
        Assert.Equal("dark", root.GetProperty("settings").GetProperty("appearance").GetProperty("themeMode").GetString());
        Assert.Equal(1.4, editor.GetProperty("sqlLineHeight").GetDouble());
        Assert.Equal(1.1, editor.GetProperty("uiScale").GetDouble());

        Assert.Equal("dbx-settings-2026-09-06.json", SettingsTransfer.BuildFilename(new DateTime(2026, 9, 6)));
        Assert.Equal("dbx-settings-2026-01-02.json", SettingsTransfer.BuildFilename(new DateTime(2026, 1, 2)));

        string withMs = SettingsTransfer.Serialize(settings, null, new DateTimeOffset(2026, 9, 6, 1, 2, 3, 45, TimeSpan.Zero));
        Assert.Contains("\"exportedAt\": \"2026-09-06T01:02:03.045Z\"", withMs);
        Assert.DoesNotContain("\"version\"", withMs);

        SettingsTransferParseResult back = SettingsTransfer.Parse(json);
        Assert.True(back.Ok);
        Assert.Equal(settings.Theme, back.Settings.Theme);
        Assert.Equal(settings.EditorFontFamily, back.Settings.EditorFontFamily);
        Assert.Equal(settings.FontSize, back.Settings.FontSize);
        Assert.Equal(settings.SqlLineHeight, back.Settings.SqlLineHeight);
        Assert.Equal(settings.UiScale, back.Settings.UiScale);
        Assert.Equal(settings.EditorTheme, back.Settings.EditorTheme);
        Assert.Equal(settings.FontSmoothing, back.Settings.FontSmoothing);
        Assert.Equal(settings.WordWrap, back.Settings.WordWrap);
        Assert.Equal(settings.ConfirmDangerousSqlExecution, back.Settings.ConfirmDangerousSqlExecution);
        Assert.Equal(settings.ConfirmUnsavedSqlClose, back.Settings.ConfirmUnsavedSqlClose);
        Assert.Equal(settings.DefaultPageSize, back.Settings.DefaultPageSize);
        Assert.Equal(settings.UiFontFamily, back.Settings.UiFontFamily);
        Assert.Equal(settings.TableFontFamily, back.Settings.TableFontFamily);
    }

    [Fact]
    public void Settings_round_trip_through_state_store_keeps_new_appearance_fields()
    {
        using StateStore store = StateStore.OpenInMemory();
        var saved = new AppSettings
        {
            Theme = "dark",
            ThemePalette = "cobalt",
            CornerStyle = "small",
            CustomUiColors = new AppCustomUiColors { Background = "#101010", Primary = "#336699" },
            CustomUiColorsDark = AppCustomUiColors.DarkDefault,
            UiFontFamily = "Inter",
            UiScale = 1.15,
            FontSmoothing = true,
            EditorTheme = "nord",
            SqlLineHeight = 1.9,
            ConfirmDangerousSqlExecution = false,
            ConfirmUnsavedSqlClose = false,
        };
        store.SaveSettings(saved);
        AppSettings s = store.LoadSettings();
        Assert.Equal("dark", s.Theme);
        Assert.Equal("cobalt", s.ThemePalette);
        Assert.Equal("small", s.CornerStyle);
        Assert.Equal("#101010", s.CustomUiColors!.Background);
        Assert.Equal("#336699", s.CustomUiColors.Primary);
        Assert.Equal(AppCustomUiColors.DarkDefault, s.CustomUiColorsDark);
        Assert.Equal("Inter", s.UiFontFamily);
        Assert.Equal(1.15, s.UiScale);
        Assert.True(s.FontSmoothing);
        Assert.Equal("nord", s.EditorTheme);
        Assert.Equal(1.9, s.SqlLineHeight);
        Assert.False(s.ConfirmDangerousSqlExecution);
        Assert.False(s.ConfirmUnsavedSqlClose);
    }
}
