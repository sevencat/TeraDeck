namespace DbDeck.Core.Models;

/// <summary>自定义配色主题的 5 个基础颜色（对应 dbx <c>AppCustomUiColors</c>，取值均为 <c>#rrggbb</c>）。</summary>
public sealed record AppCustomUiColors
{
    public string Background { get; init; } = "#ffffff";

    public string Foreground { get; init; } = "#0a0a0a";

    public string Primary { get; init; } = "#171717";

    public string Border { get; init; } = "#e5e5e5";

    public string Sidebar { get; init; } = "#fafafa";

    /// <summary>亮色默认值（dbx <c>DEFAULT_APP_CUSTOM_UI_COLORS</c>）。</summary>
    public static AppCustomUiColors LightDefault { get; } = new();

    /// <summary>深色默认值（dbx <c>DEFAULT_APP_CUSTOM_UI_COLORS_DARK</c>）。</summary>
    public static AppCustomUiColors DarkDefault { get; } = new()
    {
        Background = "#131416",
        Foreground = "#d7d7db",
        Primary = "#d0d0d6",
        Border = "#6e6e72",
        Sidebar = "#19191c",
    };

    /// <summary>按字段名取色，供设置界面编辑单个颜色。</summary>
    public string Get(string key) => key switch
    {
        "background" => Background,
        "foreground" => Foreground,
        "primary" => Primary,
        "border" => Border,
        "sidebar" => Sidebar,
        _ => "",
    };

    public AppCustomUiColors With(string key, string value) => key switch
    {
        "background" => this with { Background = value },
        "foreground" => this with { Foreground = value },
        "primary" => this with { Primary = value },
        "border" => this with { Border = value },
        "sidebar" => this with { Sidebar = value },
        _ => this,
    };

    public static AppCustomUiColors DefaultsFor(bool isDark) => isDark ? DarkDefault : LightDefault;
}
