using AwAUI.UI;
using DbDeck.App.Services;
using DbDeck.Core.Models;
using DbDeck.Core.Services;

namespace DbDeck.App;

/// <summary>根节点外观的响应式部分属性：随 <c>ShellStore</c> 与 <c>SettingsStore</c> 变化刷新。</summary>
public partial class App
{
    [Computed(Name = "CornerStyle")] string ComputeCornerStyle() => AppTheme.NormalizeAppCornerStyle(_settings.CornerStyle);

    [Computed(Name = "RootClass")] string ComputeRootClass()
    {
        var sb = new System.Text.StringBuilder("q-layout q-layout--full td-app");
        if (_shell.IsDark) sb.Append(" td-dark");
        if (_settings.FontSmoothing) sb.Append(" dbx-font-smoothing");
        // custom 走根节点 inline 变量（BuildCustomUiCssText），dbx 中不再保留上一套配色的根 class。
        if (AppTheme.NormalizeAppThemePalette(_settings.ThemePalette) != "custom" && AppTheme.GetAppThemePaletteClass(_settings.ThemePalette) is { } cls)
            sb.Append(" td-").Append(cls);
        return sb.ToString();
    }

    [Computed(Name = "RootStyle")] string ComputeRootStyle()
    {
        string mono = _settings.EditorFontFamily ?? "";
        var sb = new System.Text.StringBuilder();
        sb.Append("color-scheme: ").Append(_shell.IsDark ? "dark" : "light").Append(';');
        sb.Append(" --font-sans: ").Append(string.IsNullOrEmpty(_settings.UiFontFamily) ? AppFonts.DefaultUiFontFamily : _settings.UiFontFamily).Append(';');
        sb.Append(" --font-mono: ").Append(mono).Append(';');
        sb.Append(" --dbx-editor-font-family: ").Append(mono).Append(';');
        sb.Append(" --dbx-data-grid-font-family: ").Append(string.IsNullOrEmpty(_settings.TableFontFamily) ? AppFonts.DefaultDataGridFontFamily : _settings.TableFontFamily).Append(';');
        if (AppTheme.NormalizeAppThemePalette(_settings.ThemePalette) == "custom")
            sb.Append(' ').Append(AppTheme.BuildCustomUiCssText(ActiveCustomUiColors));
        return sb.ToString();
    }

    [Computed(Name = "ActiveCustomUiColors")] AppCustomUiColors ComputeActiveCustomUiColors() =>
        _shell.IsDark
            ? (_settings.CustomUiColorsDark ?? AppCustomUiColors.DarkDefault)
            : (_settings.CustomUiColors ?? AppCustomUiColors.LightDefault);
}
