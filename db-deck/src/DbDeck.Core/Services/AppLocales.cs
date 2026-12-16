namespace DbDeck.Core.Services;

/// <summary>语言选项（dbx <c>lib/app/localeOptions.ts</c> 的 15 项，顺序与取值一致）。</summary>
public static class AppLocales
{
    public static IReadOnlyList<LocaleOption> LocaleOptions { get; } =
    [
        new("en", "us", "English"),
        new("az", "az", "Azərbaycan"),
        new("es", "es", "Español"),
        new("fr", "fr", "Français"),
        new("id", "id", "Bahasa Indonesia"),
        new("it", "it", "Italiano"),
        new("ja", "jp", "日本語"),
        new("ko", "kr", "한국어"),
        new("pt-BR", "br", "Português"),
        new("pl", "pl", "Polski"),
        new("ru", "ru", "Русский"),
        new("th", "th", "ภาษาไทย"),
        new("tr", "tr", "Türkçe"),
        new("zh-CN", "cn", "简体中文"),
        new("zh-TW", null, "繁體中文"),
    ];

    /// <summary>界面缩放下拉选项（dbx <c>EditorSettingsDialog</c> 的 UI_SCALE 候选）。</summary>
    public static IReadOnlyList<double> UiScaleOptions { get; } = [0.75, 0.9, 0.95, 1, 1.05, 1.1, 1.15, 1.2, 1.25, 1.5, 1.75];

    public const double MinUiScale = 0.7;
    public const double MaxUiScale = 2;

    /// <summary>dbx <c>normalizeUiScale</c>：保留两位小数并夹取到 0.7..2（非有限数回退 1）。</summary>
    public static double NormalizeUiScale(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return 1;
        // JS Math.round(x) = floor(x + 0.5)
        double rounded = Math.Floor(value * 100 + 0.5) / 100;
        return Math.Min(MaxUiScale, Math.Max(MinUiScale, rounded));
    }
}

/// <summary>语言选项（dbx <c>LocaleOption</c>：<c>Flag</c> 为 emoji 旗标；<c>FlagIcon</c> 为内置 SVG 图标名，zh-TW 无图标时回落显示 <c>Flag</c>）。</summary>
public sealed record LocaleOption(string Value, string? FlagIcon, string Label)
{
    /// <summary>emoji 旗标（dbx 的 <c>flag</c> 字段）。</summary>
    public string Flag => Value switch
    {
        "en" => "\U0001F1FA\U0001F1F8",
        "az" => "\U0001F1E6\U0001F1FF",
        "es" => "\U0001F1EA\U0001F1F8",
        "fr" => "\U0001F1EB\U0001F1F7",
        "id" => "\U0001F1EE\U0001F1E9",
        "it" => "\U0001F1EE\U0001F1F9",
        "ja" => "\U0001F1EF\U0001F1F5",
        "ko" => "\U0001F1F0\U0001F1F7",
        "pt-BR" => "\U0001F1E7\U0001F1F7",
        "pl" => "\U0001F1F5\U0001F1F1",
        "ru" => "\U0001F1F7\U0001F1FA",
        "th" => "\U0001F1F9\U0001F1ED",
        "tr" => "\U0001F1F9\U0001F1F7",
        "zh-CN" => "\U0001F1E8\U0001F1F3",
        "zh-TW" => "繁",
        _ => "",
    };
}
