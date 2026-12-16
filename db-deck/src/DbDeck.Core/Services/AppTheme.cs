using System.Globalization;
using DbDeck.Core.Models;

namespace DbDeck.Core.Services;

/// <summary>dbx <c>lib/app/appTheme.ts</c> 的逐函数移植：配色主题、模式、圆角与自定义配色派生变量。</summary>
public static class AppTheme
{
    public static AppCustomUiColors DefaultCustomUiColors { get; } = AppCustomUiColors.LightDefault;

    /// <summary>5 个基础颜色定义（key / CSS 变量 / 可选 rgb 变量 / 本地化键）。</summary>
    public static IReadOnlyList<CustomUiColorDef> CustomUiColorDefs { get; } =
    [
        new("background", "--background", null, "settings.customUiBackground"),
        new("foreground", "--foreground", null, "settings.customUiForeground"),
        new("primary", "--primary", "--dbx-primary-rgb", "settings.customUiPrimary"),
        new("border", "--border", null, "settings.customUiBorder"),
        new("sidebar", "--sidebar", null, "settings.customUiSidebar"),
    ];

    /// <summary>自定义配色派生变量名（与 dbx 顺序一致）。</summary>
    public static IReadOnlyList<string> CustomUiDerivedVarNames { get; } =
    [
        "--card", "--card-foreground", "--popover", "--popover-foreground", "--secondary", "--secondary-foreground",
        "--muted", "--muted-foreground", "--accent", "--accent-foreground", "--primary-foreground",
        "--sidebar-foreground", "--sidebar-accent", "--sidebar-accent-foreground", "--sidebar-primary",
        "--sidebar-primary-foreground", "--sidebar-border", "--sidebar-ring", "--input", "--ring",
        "--dbx-chrome", "--dbx-chrome-muted", "--dbx-content", "--dbx-editor-toolbar", "--dbx-gutter",
        "--dbx-sidebar-header",
    ];

    /// <summary>14 个配色主题（dbx <c>APP_THEME_PALETTES</c>）。</summary>
    public static IReadOnlyList<AppThemePaletteOption> Palettes { get; } =
    [
        new("pearl", "settings.themePalettePearl", null, "#ffffff"),
        new("mist", "settings.themePaletteMist", "theme-soft", "#e4eaf2"),
        new("graphite", "settings.themePaletteGraphite", "theme-graphite", "#d8dce4"),
        new("cobalt", "settings.themePaletteCobalt", "theme-cobalt", "#d8e6f7"),
        new("sage", "settings.themePaletteSage", "theme-sage", "#dbe9e2"),
        new("amber", "settings.themePaletteAmber", "theme-amber", "#f4e4b8"),
        new("blush", "settings.themePaletteBlush", "theme-blush", "#f4d9e6"),
        new("vscode", "settings.themePaletteVscode", "theme-vscode", "#007acc"),
        new("idea", "settings.themePaletteIdea", "theme-idea", "#4b6eaf"),
        new("xcode", "settings.themePaletteXcode", "theme-xcode", "#0a84ff"),
        new("jetbrains", "settings.themePaletteJetbrains", "theme-jetbrains", "#7b61ff"),
        new("cursor", "settings.themePaletteCursor", "theme-cursor", "#6ba4ff"),
        new("claude", "settings.themePaletteClaude", "theme-claude", "#c47a50"),
        new("custom", "settings.themePaletteCustom", null, "#171717"),
    ];

    /// <summary>按权重混合两个十六进制颜色，返回 <c>rgb(r g b)</c>（JS Math.round 语义）。</summary>
    public static string MixHex(string a, string b, double weight)
    {
        int pa = int.Parse(a.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int pb = int.Parse(b.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int ar = (pa >> 16) & 255, ag = (pa >> 8) & 255, ab = pa & 255;
        int br = (pb >> 16) & 255, bg = (pb >> 8) & 255, bb = pb & 255;
        int r = JsRound(ar + (br - ar) * weight);
        int g = JsRound(ag + (bg - ag) * weight);
        int bl = JsRound(ab + (bb - ab) * weight);
        return $"rgb({r} {g} {bl})";
    }

    // JS Math.round(x) = floor(x + 0.5)
    static int JsRound(double x) => (int)Math.Floor(x + 0.5);

    /// <summary>在给定背景上选择白色或近黑色文字以获得最佳对比度。</summary>
    public static string ReadableTextOn(string hex) =>
        WcagContrastRatio(hex, "#ffffff") >= WcagContrastRatio(hex, "#0a0a0a") ? "#ffffff" : "#0a0a0a";

    static string RgbValue(string hex) => AppCustomUiColorValue(hex).Color;

    /// <summary>由 5 个基础颜色派生全部表面与前景变量。</summary>
    public static Dictionary<string, string> DeriveCustomUiColors(AppCustomUiColors colors)
    {
        string background = colors.Background, foreground = colors.Foreground, primary = colors.Primary, border = colors.Border, sidebar = colors.Sidebar;
        string card = MixHex(background, foreground, 0.03);
        string secondary = MixHex(background, foreground, 0.06);
        string accent = MixHex(background, foreground, 0.12);
        string primaryFg = ReadableTextOn(primary);
        string chrome = MixHex(background, foreground, 0.02);
        string chromeMuted = MixHex(background, foreground, 0.035);
        string toolbar = MixHex(background, foreground, 0.02);
        string gutter = MixHex(background, foreground, 0.035);
        string sidebarHeader = MixHex(sidebar, foreground, 0.02);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["--card"] = card,
            ["--card-foreground"] = RgbValue(foreground),
            ["--popover"] = card,
            ["--popover-foreground"] = RgbValue(foreground),
            ["--secondary"] = secondary,
            ["--secondary-foreground"] = RgbValue(foreground),
            ["--muted"] = secondary,
            ["--muted-foreground"] = MixHex(foreground, background, 0.58),
            ["--accent"] = accent,
            ["--accent-foreground"] = RgbValue(foreground),
            ["--primary-foreground"] = RgbValue(primaryFg),
            ["--sidebar-foreground"] = RgbValue(foreground),
            ["--sidebar-accent"] = MixHex(sidebar, foreground, 0.06),
            ["--sidebar-accent-foreground"] = RgbValue(foreground),
            ["--sidebar-primary"] = RgbValue(primary),
            ["--sidebar-primary-foreground"] = RgbValue(primaryFg),
            ["--sidebar-border"] = RgbValue(border),
            ["--sidebar-ring"] = RgbValue(primary),
            ["--input"] = RgbValue(border),
            ["--ring"] = RgbValue(primary),
            ["--dbx-chrome"] = chrome,
            ["--dbx-chrome-muted"] = chromeMuted,
            ["--dbx-content"] = RgbValue(background),
            ["--dbx-editor-toolbar"] = toolbar,
            ["--dbx-gutter"] = gutter,
            ["--dbx-sidebar-header"] = sidebarHeader,
        };
    }

    /// <summary>生成自定义配色的内联 CSS 声明：5 个显式变量（含 <c>--dbx-primary-rgb</c>）加上全部派生变量。</summary>
    public static string BuildCustomUiCssText(AppCustomUiColors colors)
    {
        var sb = new System.Text.StringBuilder();
        foreach (CustomUiColorDef def in CustomUiColorDefs)
        {
            AppCustomUiColorValuePair v = AppCustomUiColorValue(colors.Get(def.Key));
            sb.Append(def.VarName).Append(": ").Append(v.Color).Append(';');
            if (def.RgbVarName is not null) sb.Append(' ').Append(def.RgbVarName).Append(": ").Append(v.RgbTriplet).Append(';');
        }
        foreach (KeyValuePair<string, string> kv in DeriveCustomUiColors(colors))
            sb.Append(' ').Append(kv.Key).Append(": ").Append(kv.Value).Append(';');
        return sb.ToString();
    }

    public static string NormalizeAppThemeMode(string? value)
    {
        if (value == "soft-light") return "light";
        if (value == "soft-dark") return "dark";
        if (value == "soft-system") return "system";
        if (value is "dark" or "light" or "system") return value;
        return "light";
    }

    public static string NormalizeAppThemePalette(string? value)
    {
        if (value is "mist" or "graphite" or "cobalt" or "sage" or "amber" or "blush" or "vscode" or "idea" or "xcode" or "jetbrains" or "cursor" or "claude" or "custom" or "pearl")
            return value;
        return "pearl";
    }

    public static bool IsValidHex(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);

    public static AppCustomUiColors NormalizeAppCustomUiColors(AppCustomUiColors? value)
    {
        AppCustomUiColors source = value ?? AppCustomUiColors.LightDefault;
        return new AppCustomUiColors
        {
            Background = IsValidHex(source.Background) ? source.Background : AppCustomUiColors.LightDefault.Background,
            Foreground = IsValidHex(source.Foreground) ? source.Foreground : AppCustomUiColors.LightDefault.Foreground,
            Primary = IsValidHex(source.Primary) ? source.Primary : AppCustomUiColors.LightDefault.Primary,
            Border = IsValidHex(source.Border) ? source.Border : AppCustomUiColors.LightDefault.Border,
            Sidebar = IsValidHex(source.Sidebar) ? source.Sidebar : AppCustomUiColors.LightDefault.Sidebar,
        };
    }

    public static AppCustomUiColorValuePair AppCustomUiColorValue(string hex)
    {
        string value = hex.Replace("#", "");
        // JS parseInt 遇到非法字符返回 NaN（渲染为 "NaN"），这里保持同样语义而不抛异常。
        int r = ParseHexChunk(value, 0);
        int g = ParseHexChunk(value, 2);
        int b = ParseHexChunk(value, 4);
        return new AppCustomUiColorValuePair($"rgb({r} {g} {b})", $"{r}, {g}, {b}");
    }

    static string Chunk(string value, int start, int length) =>
        start >= value.Length ? "" : value.Substring(start, Math.Min(length, value.Length - start));

    static int ParseHexChunk(string value, int start) =>
        int.TryParse(Chunk(value, start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int n) ? n : -1;

    static int ParseDecimal(string value) =>
        int.TryParse(value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) ? n : -1;

    static (double R, double G, double B) RgbChannels(string value)
    {
        string trimmed = value.Trim();
        // 与 dbx /^rgb\((\d+)\s+(\d+)\s+(\d+)\)$/ 一致：只接受十进制整数。
        if (trimmed.StartsWith("rgb(", StringComparison.Ordinal) && trimmed.EndsWith(")", StringComparison.Ordinal))
        {
            string inner = trimmed.Substring(4, trimmed.Length - 5);
            string[] parts = inner.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3 && parts.All(p => p.All(char.IsAsciiDigit)))
                return (ParseDecimal(parts[0]), ParseDecimal(parts[1]), ParseDecimal(parts[2]));
        }
        string hex = trimmed.Replace("#", "");
        return (ParseHexChunk(hex, 0), ParseHexChunk(hex, 2), ParseHexChunk(hex, 4));
    }

    /// <summary>WCAG 2.x 相对亮度，0（黑）.. 1（白）。接受 <c>#rrggbb</c> 或 <c>rgb(r g b)</c>。</summary>
    public static double HexRelativeLuminance(string color)
    {
        (double r8, double g8, double b8) = RgbChannels(color);
        static double ToLinear(double channel)
        {
            double c = channel / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * ToLinear(r8) + 0.7152 * ToLinear(g8) + 0.0722 * ToLinear(b8);
    }

    /// <summary>WCAG 2.x 对比度，1..21。</summary>
    public static double WcagContrastRatio(string a, string b)
    {
        double la = HexRelativeLuminance(a), lb = HexRelativeLuminance(b);
        double lighter = Math.Max(la, lb), darker = Math.Min(la, lb);
        return (lighter + 0.05) / (darker + 0.05);
    }

    /// <summary>根据自定义背景亮度决定生效的亮/暗外观。</summary>
    public static string CustomUiAppearance(AppCustomUiColors colors) =>
        HexRelativeLuminance(colors.Background) < 0.2 ? "dark" : "light";

    /// <summary>dbx <c>getTauriThemeForMode</c>：system 返回 null（跟随系统），否则返回解析后的外观。</summary>
    public static string? GetWindowThemeForMode(string mode) =>
        IsSystemAppThemeMode(mode) ? null : ResolveAppThemeAppearance(mode, false);

    public static string NormalizeAppCornerStyle(string? value) => value is "none" or "small" ? value : "large";

    public static string? GetAppThemePaletteClass(string palette) =>
        Palettes.FirstOrDefault(p => p.Value == palette)?.ClassName;

    public static bool IsSystemAppThemeMode(string mode) => mode == "system";

    public static string ResolveAppThemeAppearance(string mode, bool systemPrefersDark)
    {
        if (IsSystemAppThemeMode(mode)) return systemPrefersDark ? "dark" : "light";
        return mode == "dark" ? "dark" : "light";
    }
}

/// <summary>自定义配色颜色定义。</summary>
public sealed record CustomUiColorDef(string Key, string VarName, string? RgbVarName, string LabelKey);

/// <summary>自定义配色选项。</summary>
public sealed record AppThemePaletteOption(string Value, string LabelKey, string? ClassName, string PreviewColor);

/// <summary>一个颜色的 rgb 与三元组写法。</summary>
public readonly record struct AppCustomUiColorValuePair(string Color, string RgbTriplet);
