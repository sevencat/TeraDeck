using AwAUI.Headless;
using AwAUI.UI;
using DbDeck.App.Services;
using DbDeck.Core.Models;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.App.HeadlessTests;

// Headless 应用的 AppServices 使用进程级静态单例（AwAUI Stores.Default），多个 HeadlessApp 不能并行。
[Collection("headless-app")]
public sealed class AppearanceTests
{
    static bool HasClass(Element e, string cls) => e.ClassName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls);

    static HeadlessStorageProvider Storage(HeadlessApp app) => app.Platform.HeadlessStorageProvider;

    static void UseInMemoryCore() => AppServices.CoreFactory = () => CoreHost.CreateInMemory();

    static void TearDown()
    {
        AppServices.CoreFactory = null;
        AppServices.SystemFontLoader = null;
    }

    /// <summary>直接派发点击（不经过命中测试），用于滚动视口外或文字节点内部的按钮。</summary>
    static void ClickElement(HeadlessApp app, Element target)
    {
        var input = app.Root.Input;
        input.Click(target, target.BoundingRect.Center);
        app.Platform.RunFrame();
    }

    /// <summary>把目标滚进最近的滚动容器视口（与用户滚动设置页一致），再直接派发点击。</summary>
    static void ClickInSettings(HeadlessApp app, Element target)
    {
        if (target.GetScrollContainer() is { } scroll) scroll.JumpTo(0, Math.Clamp(target.BoundingRect.Y - 80, 0, scroll.MaxOffset.Y));
        app.Platform.RunFrame();
        ClickElement(app, target);
    }

    static List<Element> Classed(HeadlessApp app, string className) =>
        app.All().Where(e => HasClass(e, className)).ToList();

    /// <summary>按视觉位置（先行后列）排序，避免依赖 All() 的深度优先遍历顺序。</summary>
    static List<Element> ClassedInOrder(HeadlessApp app, string className)
    {
        var list = Classed(app, className);
        list.Sort((a, b) =>
        {
            int c = a.BoundingRect.Y.CompareTo(b.BoundingRect.Y);
            if (Math.Abs(a.BoundingRect.Y - b.BoundingRect.Y) < 4) c = a.BoundingRect.X.CompareTo(b.BoundingRect.X);
            return c;
        });
        return list;
    }

    /// <summary>按视觉位置（先行后列）取带指定 class 的输入框，避免依赖 All() 遍历顺序。</summary>
    static List<InputElement> InputsInOrder(HeadlessApp app, string className)
    {
        var list = app.All().OfType<InputElement>().Where(e => HasClass(e, className)).ToList();
        list.Sort((a, b) =>
        {
            int c = a.BoundingRect.Y.CompareTo(b.BoundingRect.Y);
            if (Math.Abs(a.BoundingRect.Y - b.BoundingRect.Y) < 4) c = a.BoundingRect.X.CompareTo(b.BoundingRect.X);
            return c;
        });
        return list;
    }

    /// <summary>按 .td-settings__field 的标签文本定位下拉选择框（避免依赖视觉排序下标）。</summary>
    static Element SelectByLabel(HeadlessApp app, string label)
    {
        var field = app.All().First(e => HasClass(e, "td-settings__field")
            && app.All().Any(l => HasClass(l, "td-settings__label") && l.TextContent.Trim() == label && IsDescendant(e, l)));
        return app.All().First(e => HasClass(e, "td-settings__select") && IsDescendant(field, e));
    }

    static bool IsDescendant(Element ancestor, Element node)
    {
        for (var p = node.Parent; p != null; p = p.Parent)
            if (ReferenceEquals(p, ancestor)) return true;
        return false;
    }


    /// <summary>每个选项可见文本（忽略勾选标记/空白图标等装饰节点），按视觉顺序排列。</summary>
    static List<string> OptionTexts(HeadlessApp app)
    {
        var options = ClassedInOrder(app, "td-settings__option");
        var texts = options.Select(o => string.Concat(o.Children
            .Where(c => !HasClass(c, "td-settings__lang") && !HasClass(c, "td-settings__swatch") && !HasClass(c, "td-settings__option-check"))
            .Select(c => c.TextContent.Trim()))).ToList();
        return texts;
    }

    /// <summary>按选项显示文本精确匹配（优先于包含匹配，避免自定义 CSS 字体栈标签误命中）。</summary>
    static Element OptionByText(HeadlessApp app, string text) =>
        Classed(app, "td-settings__option").FirstOrDefault(o =>
            o.Children.Where(c => !HasClass(c, "td-settings__lang") && !HasClass(c, "td-settings__swatch") && !HasClass(c, "td-settings__option-check"))
                .Any(c => c.TextContent.Trim() == text))
        ?? Classed(app, "td-settings__option").First(o => o.TextContent.Contains(text, StringComparison.Ordinal));

    /// <summary>
    /// 仅字体下拉选项（排除「使用“…”」自定义项）的原始值：title 为 "显示名\n原始值"（displayName ≠ option 时，与 dbx SearchableSelect optionTitle 一致），
    /// 否则 title 即原始值。取最后一行还原原始值。
    /// </summary>
    static IEnumerable<string> OptionTitles(HeadlessApp app) =>
        ClassedInOrder(app, "td-settings__option").Where(o => !HasClass(o, "td-settings__option-custom"))
            .Select(o => (o.GetAttribute("title") ?? string.Empty).Split('\n')[^1]);

    /// <summary>系统字体选项对应的 CSS 字体栈（与 dbx buildFontFamilyOptions 一致）。</summary>
    static List<string> SystemFontOptionValues(IReadOnlyList<string> systemFonts) =>
        systemFonts.Select(AppFonts.CssFontFamilyForName).ToList();

    /// <summary>设置页异步操作（文件选择 / 读取写入）完成后推进帧，直到条件成立。</summary>
    static void WaitFor(HeadlessApp app, Func<bool> condition, int timeoutMs = 5000) =>
        app.WaitUntil(condition, timeoutMs);

    static void OpenSettings(HeadlessApp app)
    {
        app.Click(HeadlessApp.ToolbarButton(app, "设置"));
        Assert.Equal("settings", app.Shell.ActiveView);
        Assert.Empty(app.UnhandledErrors);
    }

    /// <summary>按视觉位置取第一个文本匹配的按钮（同名按钮如「恢复默认」分属设置内容区与页脚）。</summary>
    static Element Button(HeadlessApp app, string text) =>
        app.All().Where(e => e.GetType().Name == "ButtonElement" && e.TextContent.Trim() == text)
            .OrderBy(e => e.BoundingRect.Y).ThenBy(e => e.BoundingRect.X)
            .First();

    /// <summary>页脚 .td-settings__footer 内的按钮（与内容区同名按钮如字体平滑开关「关闭」区分）。</summary>
    static Element FooterButton(HeadlessApp app, string text)
    {
        Element footer = app.All().First(e => HasClass(e, "td-settings__footer"));
        return app.All().Where(e => e.GetType().Name == "ButtonElement" && e.TextContent.Trim() == text && IsDescendant(footer, e))
            .OrderBy(e => e.BoundingRect.X).First();
    }

    static void ClickFooterButton(HeadlessApp app, string text) => ClickButton(app, FooterButton(app, text));

    static void ClickButton(HeadlessApp app, string text) => ClickButton(app, Button(app, text));

    static void ClickButton(HeadlessApp app, Element button)
    {
        // 与用户点击一致：先确保按钮在滚动容器视口内（页脚/自定义颜色区按钮滚出视口时命中测试会落到别的元素上）。
        if (button.GetScrollContainer() is { } scroll) scroll.JumpTo(0, Math.Clamp(button.BoundingRect.Y - 80, 0, scroll.MaxOffset.Y));
        app.Platform.RunFrame();
        ClickElement(app, button);
        Assert.Empty(app.UnhandledErrors);
    }

    static void ClickClass(HeadlessApp app, string className) =>
        ClickElement(app, app.All().First(e => HasClass(e, className)));

    static void TypeInto(HeadlessApp app, string className, string text) =>
        TypeInto(app, app.All().OfType<InputElement>().First(e => HasClass(e, className)), text);

    static void TypeInto(HeadlessApp app, InputElement input, string text, bool assertValue = true)
    {
        // 与真实输入框一致：先全选已有内容，再提交新文本（否则会在原值后追加）。
        Assert.True(input.Focus());
        input.SelectAll();
        app.Platform.RunFrame();
        if (text.Length == 0)
        {
            // 先删掉选区（退格类操作），再提交空输入；HeadlessTextInput.CommitComposition("") 单独不会清空值。
            app.Window.HeadlessTextInput.CommitComposition("x");
            app.Platform.RunFrame();
            Assert.True(input.Focus());
            input.SelectAll();
            app.Platform.RunFrame();
            app.Window.HeadlessTextInput.CommitComposition("\b");
            app.Platform.RunFrame();
        }
        else
        {
            app.Window.HeadlessTextInput.CommitComposition(text);
            app.Platform.RunFrame();
        }
        if (assertValue) Assert.Equal(text, input.Value);
    }

    /// <summary>先把输入框滚入设置页视口（模拟用户滚动到自定义颜色区）再全选输入。</summary>
    static void TypeIntoScrolled(HeadlessApp app, InputElement input, string text, bool assertValue = true)
    {
        if (input.GetScrollContainer() is { } scroll) scroll.JumpTo(0, Math.Clamp(input.BoundingRect.Y - 120, 0, scroll.MaxOffset.Y));
        app.Platform.RunFrame();
        TypeInto(app, input, text, assertValue);
    }

    static List<InputElement> AppAllColorInputs(HeadlessApp app) =>
        app.All().OfType<InputElement>().Where(e => HasClass(e, "td-settings__color-input")).ToList();

    // ---- 根节点外观 ----

    [Fact]
    public void Initial_root_class_corner_and_light_tokens()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            Element root = app.AppRoot;
            Assert.Equal("q-layout q-layout--full td-app", root.ClassName);
            Assert.Equal("large", root.GetAttribute("data-corner-style"));
            Assert.Contains("color-scheme: light;", root.InlineStyle);
            Assert.Contains("--font-sans:", root.InlineStyle);
            var cs = root.ComputedStyle!;
            Assert.Equal("rgb(255, 255, 255)", cs.BackgroundColor.ToString());
            Assert.Equal("rgb(10, 10, 10)", cs.Color.ToString());
            Assert.Equal("Light", cs.ColorScheme.ToString());
            Assert.Equal(1.0, app.Root.Host!.RootFontScale);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Palette_classes_and_dark_tokens_follow_root_state()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            Element root = app.AppRoot;

            app.Shell.IsDark = true;
            app.Platform.RunFrame();
            Assert.Equal("q-layout q-layout--full td-app td-dark", root.ClassName);
            Assert.Equal("rgb(19, 20, 22)", root.ComputedStyle!.BackgroundColor.ToString());
            Assert.Equal("rgb(215, 215, 219)", root.ComputedStyle!.Color.ToString());
            Assert.Equal("Dark", root.ComputedStyle!.ColorScheme.ToString());

            // soft / mist 配色：根 class 与明暗两套基础令牌均被配色覆盖（palettes.css 不依赖规则顺序）。
            app.Shell.IsDark = false;
            app.Settings.ThemePalette = "mist";
            app.Platform.RunFrame();
            Assert.Contains("td-theme-soft", root.ClassName.Split(' '));
            Assert.DoesNotContain("td-dark", root.ClassName.Split(' '));
            Assert.Equal("rgb(250, 251, 253)", root.ComputedStyle!.BackgroundColor.ToString());
            Assert.Equal("rgb(40, 44, 52)", root.ComputedStyle!.Color.ToString());

            app.Shell.IsDark = true;
            app.Platform.RunFrame();
            Assert.Equal("q-layout q-layout--full td-app td-dark td-theme-soft", root.ClassName);
            Assert.Equal("rgb(31, 33, 37)", root.ComputedStyle!.BackgroundColor.ToString());
            Assert.Equal("rgb(202, 206, 214)", root.ComputedStyle!.Color.ToString());

            app.Settings.ThemePalette = "pearl";
            app.Settings.CornerStyle = "none";
            app.Platform.RunFrame();
            Assert.Equal("none", root.GetAttribute("data-corner-style"));
            Assert.Equal("q-layout q-layout--full td-app td-dark", root.ClassName);

            app.Settings.CornerStyle = "small";
            app.Settings.FontSmoothing = true;
            app.Platform.RunFrame();
            Assert.Equal("small", root.GetAttribute("data-corner-style"));
            Assert.Contains("dbx-font-smoothing", root.ClassName.Split(' '));
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Custom_palette_writes_root_inline_variables_and_hides_palette_class()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);
            app.Settings.ThemePalette = "custom";
            app.Platform.RunFrame();
            Element root = app.AppRoot;
            // custom 不再保留上一套配色的根 class，而是把当前明暗模式的自定义颜色写成根 inline 变量。
            Assert.DoesNotContain(root.ClassName.Split(' '), c => c.StartsWith("td-theme-", StringComparison.Ordinal));
            Assert.Contains(AppTheme.BuildCustomUiCssText(AppCustomUiColors.LightDefault), root.InlineStyle);
            Assert.Contains("恢复默认", root.TextContent);
            Assert.Contains("正在编辑：浅色配色", root.TextContent);

            app.Shell.IsDark = true;
            app.Platform.RunFrame();
            Assert.Contains(AppTheme.BuildCustomUiCssText(AppCustomUiColors.DarkDefault), root.InlineStyle);
            Assert.Contains("正在编辑：深色配色", root.TextContent);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    // ---- 设置页交互 ----

    [Fact]
    public void Theme_buttons_write_settings_persist_and_resolve_system_mode()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);

            ClickButton(app, "暗色");
            Assert.Equal("dark", app.Settings.Theme);
            Assert.Equal("dark", AppServices.Core.Settings.Current.Theme);
            Assert.True(app.Shell.IsDark);
            Assert.Contains("td-dark", app.AppRoot.ClassName.Split(' '));
            Assert.Contains("dbx-choice-selected", Button(app, "暗色").ClassName.Split(' '));

            ClickButton(app, "亮色");
            Assert.Equal("light", app.Settings.Theme);
            Assert.False(app.Shell.IsDark);
            Assert.DoesNotContain("td-dark", app.AppRoot.ClassName.Split(' '));

            // 跟随系统：系统偏好暗色时解析为暗色。
            app.Shell.SystemPrefersDark = true;
            ClickButton(app, "跟随系统");
            Assert.Equal("system", app.Settings.Theme);
            Assert.True(app.Shell.IsDark);
            Assert.Contains("dbx-choice-selected", Button(app, "跟随系统").ClassName.Split(' '));

            app.Shell.SystemPrefersDark = false;
            ClickButton(app, "跟随系统");
            Assert.False(app.Shell.IsDark);

            // 工具栏暗色/亮色按钮与设置页主题同步。
            app.Click(HeadlessApp.ToolbarButton(app, "暗色"));
            Assert.Equal("dark", app.Settings.Theme);
            Assert.Equal("dark", AppServices.Core.Settings.Current.Theme);
            app.Click(HeadlessApp.ToolbarButton(app, "亮色"));
            Assert.Equal("light", app.Settings.Theme);
            Assert.Equal("light", AppServices.Core.Settings.Current.Theme);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Corner_style_and_font_smoothing_buttons_apply_and_persist()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);

            ClickButton(app, "无圆角");
            Assert.Equal("none", app.Settings.CornerStyle);
            Assert.Equal("none", AppServices.Core.Settings.Current.CornerStyle);
            Assert.Equal("none", app.AppRoot.GetAttribute("data-corner-style"));
            Assert.Contains("dbx-choice-selected", Button(app, "无圆角").ClassName.Split(' '));

            ClickButton(app, "小圆角");
            Assert.Equal("small", AppServices.Core.Settings.Current.CornerStyle);
            Assert.Equal("small", app.AppRoot.GetAttribute("data-corner-style"));

            ClickButton(app, "大圆角");
            Assert.Equal("large", AppServices.Core.Settings.Current.CornerStyle);

            Element sw = app.All().First(e => HasClass(e, "td-settings__switch"));
            Assert.Equal("关闭", sw.TextContent.Trim());
            ClickInSettings(app, sw);
            Assert.True(app.Settings.FontSmoothing);
            Assert.True(AppServices.Core.Settings.Current.FontSmoothing);
            Assert.Contains("dbx-font-smoothing", app.AppRoot.ClassName.Split(' '));
            sw = app.All().First(e => HasClass(e, "td-settings__switch"));
            Assert.Equal("开启", sw.TextContent.Trim());
            Assert.Contains("td-settings__switch--on", sw.ClassName.Split(' '));
            ClickInSettings(app, sw);
            Assert.False(AppServices.Core.Settings.Current.FontSmoothing);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Locale_palette_scale_options_select_search_and_close_list()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);

            // 顶部三列：语言 / 配色主题 / 界面缩放；下方两列为界面字体 / 查询结果网格字体。
            Assert.Equal(5, Classed(app, "td-settings__select").Count);
            Element localeSelect = SelectByLabel(app, "语言 / Language");
            Assert.Contains("简体中文", localeSelect.TextContent);
            Assert.Contains(app.All().Where(e => HasClass(e, "td-settings__lang")), e => e.TextContent == "\U0001F1E8\U0001F1F3");

            // 语言列表：点击语言选择框展开（dbx 为无搜索的 Select）；每项带旗标。
            ClickInSettings(app, localeSelect);
            var localeOptions = Classed(app, "td-settings__option");
            Assert.Equal(AppLocales.LocaleOptions.Count, localeOptions.Count);
            Assert.All(localeOptions, o => Assert.Contains(o.Children, c => HasClass(c, "td-settings__lang")));
            Assert.Equal(AppLocales.LocaleOptions.Select(o => o.Label), OptionTexts(app));

            // 选择 English：写入 dbx LOCALE_OPTIONS 的取值 "en" 并收起列表。
            ClickElement(app, OptionByText(app, "English"));
            Assert.Equal("en", app.Settings.Language);
            Assert.Equal("en", AppServices.Core.Settings.Current.Language);
            Assert.Empty(Classed(app, "td-settings__option"));
            Assert.Contains("English", SelectByLabel(app, "语言 / Language").TextContent);

            // 再次展开后选项完整；未匹配默认值以外的情况由 _localeCurrent 回落首项。
            ClickInSettings(app, SelectByLabel(app, "语言 / Language"));
            Assert.Equal(AppLocales.LocaleOptions.Count, Classed(app, "td-settings__option").Count);
            ClickElement(app, OptionByText(app, "简体中文"));
            Assert.Equal("zh-CN", app.Settings.Language);

            // 配色主题：pearl 默认；选择「雾灰」后根 class 变为 td-theme-soft。
            Assert.Equal("pearl", app.Settings.ThemePalette);
            Assert.Equal(14, AppTheme.Palettes.Count);
            Element paletteSelect = SelectByLabel(app, "配色主题");
            Assert.Contains("洁白", paletteSelect.TextContent);
            ClickInSettings(app, paletteSelect);
            Assert.Equal(14, Classed(app, "td-settings__option").Count);
            // 配色标签：AppTheme.Palettes 的 LabelKey 带 "settings." 前缀（dbx i18n 键）。
            Assert.Equal(AppTheme.Palettes.Select(p => AppThemePaletteLabel(p.LabelKey)).ToList(), OptionTexts(app));
            ClickElement(app, OptionByText(app, "雾灰"));
            Assert.Equal("mist", app.Settings.ThemePalette);
            Assert.Equal("mist", AppServices.Core.Settings.Current.ThemePalette);
            Assert.Contains("td-theme-soft", app.AppRoot.ClassName.Split(' '));
            Assert.Empty(Classed(app, "td-settings__option"));

            // 界面缩放：选择 125% 后持久化并写回 Host.RootFontScale。
            Element scaleSelect = SelectByLabel(app, "界面缩放");
            Assert.Equal("100%", scaleSelect.TextContent.Trim());
            ClickInSettings(app, scaleSelect);
            Assert.Equal(AppLocales.UiScaleOptions.Select(s => $"{Math.Round(s * 100)}%").ToList(), OptionTexts(app));
            Element opt = Classed(app, "td-settings__option").First(o => o.TextContent.Trim() == "125%");
            ClickElement(app, opt);
            Assert.Equal(1.25, app.Settings.UiScale);
            Assert.Equal(1.25, AppServices.Core.Settings.Current.UiScale);
            Assert.Equal(1.25, app.Root.Host!.RootFontScale);
            Assert.Equal("125%", SelectByLabel(app, "界面缩放").TextContent.Trim());

            // 恢复 100%。
            ClickInSettings(app, SelectByLabel(app, "界面缩放"));
            ClickElement(app, Classed(app, "td-settings__option").First(o => o.TextContent.Trim() == "100%"));
            Assert.Equal(1.0, app.Root.Host!.RootFontScale);
            Assert.Equal("100%", SelectByLabel(app, "界面缩放").TextContent.Trim());
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    static string AppThemePaletteLabel(string labelKey) => labelKey switch
    {
        "settings.themePalettePearl" => "洁白",
        "settings.themePaletteMist" => "雾灰",
        "settings.themePaletteGraphite" => "钛灰",
        "settings.themePaletteCobalt" => "钴蓝",
        "settings.themePaletteSage" => "青绿",
        "settings.themePaletteAmber" => "暖黄",
        "settings.themePaletteBlush" => "樱粉",
        "settings.themePaletteVscode" => "VS Code",
        "settings.themePaletteIdea" => "IDEA",
        "settings.themePaletteXcode" => "Xcode",
        "settings.themePaletteJetbrains" => "JetBrains",
        "settings.themePaletteCursor" => "Cursor",
        "settings.themePaletteClaude" => "Claude Code",
        "settings.themePaletteCustom" => "自定义",
        _ => labelKey,
    };

    [Fact]
    public void Ui_and_table_font_options_select_update_css_vars_and_close_list()
    {
        UseInMemoryCore();
        IReadOnlyList<string> sysFonts = ["Arial", "Segoe UI"];
        AppServices.SystemFontLoader = () => sysFonts;
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);

            // 界面字体下拉（视觉顺序第 4 个选择框）：选项顺序 [系统默认, DBX 默认, ...等宽预设, ...系统字体, 已选值]。
            Element uiSelect = SelectByLabel(app, "界面字体");
            Assert.Equal("DBX 默认", uiSelect.Children.First(c => HasClass(c, "td-settings__font-label")).TextContent.Trim());
            Assert.Contains("font-family: " + AppFonts.DefaultUiFontFamily, uiSelect.Children.First(c => HasClass(c, "td-settings__font-label")).InlineStyle ?? string.Empty);
            // 打开前选项不含系统字体；打开后异步加载系统字体（dbx onUiFontFamilyOpenChange）并追加到预设之后。
            ClickInSettings(app, uiSelect);
            List<string> expectedUi = [
                AppFonts.SystemUiFontFamily, AppFonts.DefaultUiFontFamily,
                .. AppFonts.FontFamilies.Select(f => f.Value),
                .. SystemFontOptionValues(sysFonts),
            ];
            try { WaitFor(app, () => OptionTitles(app).SequenceEqual(expectedUi)); }
            catch (TimeoutException) { Assert.Fail("OPTIONS:\n  " + string.Join("\n  ", OptionTitles(app)) + "\nEXPECTED:\n  " + string.Join("\n  ", expectedUi) + "\nTEXTS: " + string.Join(" | ", OptionTexts(app))); }
            Assert.Equal(expectedUi, OptionTitles(app));
            Assert.Equal(AppFonts.CssFontFamilyForName("Arial"), OptionTitles(app).ElementAt(9));
            Assert.Equal(AppFonts.CssFontFamilyForName("Segoe UI"), OptionTitles(app).ElementAt(10));
            var uiTexts = OptionTexts(app);
            Assert.Equal(["系统默认", "DBX 默认", "Fira Code", "JetBrains Mono", "Cascadia Code", "Source Code Pro", "SF Mono / Menlo", "Consolas", "System Monospace"], uiTexts.Take(9).ToList());
            // 下拉含搜索输入框，占位文案与 dbx settings.searchFont 一致。
            var uiSearch = app.All().OfType<InputElement>().First(e => HasClass(e, "td-settings__option-search"));
            Assert.Equal("搜索字体...", uiSearch.GetAttribute("placeholder"));
            // 选中项带勾选标记与 --active。
            var active = Classed(app, "td-settings__option--active");
            Assert.Single(active);
            Assert.Equal("DBX 默认", active[0].Children.First(c => HasClass(c, "td-settings__font-option")).TextContent.Trim());
            Assert.Equal("✓", active[0].Children.First(c => HasClass(c, "td-settings__option-check")).TextContent.Trim());
            ClickElement(app, OptionByText(app, "系统默认"));
            Assert.Equal(AppFonts.SystemUiFontFamily, app.Settings.UiFontFamily);
            Assert.Equal(AppFonts.SystemUiFontFamily, AppServices.Core.Settings.Current.UiFontFamily);
            Assert.Contains("--font-sans: " + AppFonts.SystemUiFontFamily, app.AppRoot.InlineStyle);
            Assert.Empty(Classed(app, "td-settings__option"));
            Assert.Equal("系统默认", SelectByLabel(app, "界面字体").TextContent.Trim());

            ClickInSettings(app, SelectByLabel(app, "界面字体"));
            ClickElement(app, OptionByText(app, "JetBrains Mono"));
            Assert.StartsWith("'JetBrains Mono'", app.Settings.UiFontFamily);
            Assert.Contains("--font-sans: 'JetBrains Mono'", app.AppRoot.InlineStyle);

            // 查询结果网格字体下拉（视觉顺序第 5 个选择框）：首项为 DBX 网格默认字体栈，默认选中它。
            Element tableSelect = SelectByLabel(app, "查询结果网格字体");
            Assert.Equal(AppFonts.DisplayFontFamily(AppFonts.DefaultDataGridFontFamily), tableSelect.TextContent.Trim());
            ClickInSettings(app, tableSelect);
            List<string> expectedTable = [
                AppFonts.DefaultDataGridFontFamily,
                .. AppFonts.FontFamilies.Select(f => f.Value),
                .. SystemFontOptionValues(sysFonts),
            ];
            Assert.Equal(expectedTable, OptionTitles(app));
            var tableTexts = OptionTexts(app);
            Assert.Equal([AppFonts.DisplayFontFamily(AppFonts.DefaultDataGridFontFamily), "Fira Code", "JetBrains Mono", "Cascadia Code", "Source Code Pro", "SF Mono / Menlo", "Consolas", "System Monospace"], tableTexts.Take(8).ToList());
            var tableActive = Classed(app, "td-settings__option--active");
            Assert.Single(tableActive);
            Assert.Equal(AppFonts.DisplayFontFamily(AppFonts.DefaultDataGridFontFamily), tableActive[0].Children.First(c => HasClass(c, "td-settings__font-option")).TextContent.Trim());
            ClickElement(app, OptionByText(app, "Fira Code"));
            Assert.Equal(AppFonts.DefaultMonoFontFamily, app.Settings.TableFontFamily);
            Assert.Equal(AppFonts.DefaultMonoFontFamily, AppServices.Core.Settings.Current.TableFontFamily);
            Assert.Contains("--dbx-data-grid-font-family: " + AppFonts.DefaultMonoFontFamily, app.AppRoot.InlineStyle);
            Assert.Empty(Classed(app, "td-settings__option"));

            // 再点一次已展开的下拉会收起列表。
            ClickInSettings(app, SelectByLabel(app, "查询结果网格字体"));
            Assert.NotEmpty(Classed(app, "td-settings__option"));
            ClickInSettings(app, SelectByLabel(app, "查询结果网格字体"));
            Assert.Empty(Classed(app, "td-settings__option"));

            // 语言列表同理：再点一次收起。
            ClickInSettings(app, SelectByLabel(app, "语言 / Language"));
            Assert.NotEmpty(Classed(app, "td-settings__option"));
            ClickInSettings(app, SelectByLabel(app, "语言 / Language"));
            Assert.Empty(Classed(app, "td-settings__option"));
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Custom_font_search_filter_and_custom_option_commit_normalized_stack()
    {
        UseInMemoryCore();
        IReadOnlyList<string> sysFonts = ["Arial", "Segoe UI"];
        AppServices.SystemFontLoader = () => sysFonts;
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);

            // 界面字体：打开下拉后在搜索框输入。输入过程不写入设置（dbx 只在点选时提交）。
            ClickInSettings(app, SelectByLabel(app, "界面字体"));
            WaitFor(app, () => Classed(app, "td-settings__option").Count == 11);
            // 输入会触发下拉重渲染（字体列表重建），每次输入前重新取搜索框引用。
            InputElement SearchBox() => app.All().OfType<InputElement>().First(e => HasClass(e, "td-settings__option-search"));
            TypeInto(app, SearchBox(), "mono");
            Assert.Empty(app.UnhandledErrors);
            // filterDatabaseOptions（dbx databaseOptionSearch.ts）：
            // 选项顺序 [系统默认, DBX 默认, Fira Code, JetBrains Mono, Cascadia Code, Source Code Pro, SF Mono / Menlo, Consolas, System Monospace, Arial, Segoe UI]
            // raw 是完整 CSS 字体栈，label 是显示名。
            // - tier 0/1：raw/label 相等或以 "mono" 开头：无。
            // - tier 2（词边界）：Fira Code 等预设栈含 "monospace" 词边界命中；JetBrains Mono 的 label "jetbrains mono" 同理；
            //   Arial/Segoe UI 的栈含 "monospace" 也命中 tier 2，按原选项顺序排在预设之后。
            Assert.Equal(["Fira Code", "JetBrains Mono", "Cascadia Code", "Source Code Pro", "SF Mono / Menlo", "Consolas", "System Monospace", "Arial", "Segoe UI"], OptionTexts(app).Where(t => !t.StartsWith("使用", StringComparison.Ordinal)).ToList());
            // "mono" 不是任何现有选项的完整字体栈，allow-custom 追加「使用“mono”」。
            Assert.Single(Classed(app, "td-settings__option-custom"));
            Assert.DoesNotContain("系统默认", OptionTexts(app));
            Assert.DoesNotContain("DBX 默认", OptionTexts(app));
            Assert.Equal(AppFonts.DefaultUiFontFamily, app.Settings.UiFontFamily);

            // 自定义项：normalizeCustomFontFamilyInput 归一化后显示「使用“<可读名>”」。
            TypeInto(app, SearchBox(), "  Cascadia Code  ");
            Assert.Contains("Cascadia Code", OptionTexts(app));
            // Fira Code 预设栈（'Fira Code', 'Cascadia Code', …）也以词边界命中 "Cascadia Code"（与 dbx filterDatabaseOptions 一致）。
            Assert.Equal(["Cascadia Code", "Fira Code"], OptionTexts(app).Where(t => !t.StartsWith("使用", StringComparison.Ordinal)).ToList());
            var custom = Classed(app, "td-settings__option-custom");
            Assert.Single(custom);
            Assert.Equal("使用“Cascadia Code”", custom[0].Children.First(c => HasClass(c, "td-settings__font-option")).TextContent.Trim());
            Assert.Equal(AppFonts.DefaultUiFontFamily, app.Settings.UiFontFamily);

            ClickElement(app, custom[0]);
            string expected = AppFonts.CssFontFamilyForName("Cascadia Code");
            Assert.StartsWith("'Cascadia Code', ", expected);
            Assert.Equal(expected, app.Settings.UiFontFamily);
            Assert.Equal(expected, AppServices.Core.Settings.Current.UiFontFamily);
            Assert.Contains("--font-sans: " + expected, app.AppRoot.InlineStyle);
            Assert.Empty(Classed(app, "td-settings__option"));
            Assert.Equal("Cascadia Code", SelectByLabel(app, "界面字体").TextContent.Trim());

            // 再次打开：搜索词已清空；自定义选项值已在选项列表里（不与系统字体重复），不再重复出现自定义项。
            ClickInSettings(app, SelectByLabel(app, "界面字体"));
            var reopened = app.All().OfType<InputElement>().First(e => HasClass(e, "td-settings__option-search"));
            Assert.Equal("", reopened.Value);
            // 系统字体列表为异步加载：先等其追加完成再断言总数。
            // 选项 = [系统默认, DBX 默认, 7 预设, Arial, Segoe UI, 已选自定义值栈] = 12：自定义栈与预设 Cascadia 的栈不同（预设带 Cascadia Mono 在第二位），
            // 也不等于系统字体项（系统字体栈只有首字体 + 等宽回退），因此追加在末尾且不再重复出现「使用“…”」自定义项。
            WaitFor(app, () => Classed(app, "td-settings__option").Count == 12);
            Assert.Equal(expected, OptionTitles(app).Last());
            Assert.Empty(Classed(app, "td-settings__option-custom"));

            // 空白查询不显示自定义项且显示全部（含已选自定义值栈）。
            TypeInto(app, SearchBox(), "   ");
            Assert.Equal(12, Classed(app, "td-settings__option").Count);
            Assert.Empty(Classed(app, "td-settings__option-custom"));

            // 无匹配时仅显示自定义项（dbx v-else-if="canSelectCustom"）。
            TypeInto(app, SearchBox(), "No Such Font");
            Assert.DoesNotContain(Classed(app, "td-settings__option"), o => !HasClass(o, "td-settings__option-custom"));
            Assert.Single(Classed(app, "td-settings__option-custom"));
            ClickInSettings(app, SelectByLabel(app, "界面字体")); // 收起
            Assert.Empty(Classed(app, "td-settings__option"));

            // 含引号/逗号的字体栈原样提交，不补全等宽回退链。
            ClickInSettings(app, SelectByLabel(app, "界面字体"));
            WaitFor(app, () => Classed(app, "td-settings__option").Count >= 12);
            TypeInto(app, SearchBox(), "'Consolas', monospace");
            Assert.Single(Classed(app, "td-settings__option-custom"));
            Assert.Contains("使用“Consolas”", Classed(app, "td-settings__option-custom")[0].TextContent);
            ClickElement(app, Classed(app, "td-settings__option-custom")[0]);
            Assert.Equal("'Consolas', monospace", app.Settings.UiFontFamily);
            Assert.Contains("--font-sans: 'Consolas', monospace", app.AppRoot.InlineStyle);

            // 查询结果网格字体：同样支持搜索 + 自定义提交。
            ClickInSettings(app, SelectByLabel(app, "查询结果网格字体"));
            WaitFor(app, () => Classed(app, "td-settings__option").Count >= 10);
            TypeInto(app, SearchBox(), "cascadia");
            // 两条预设栈都以词边界命中（tier 2：按 ',' 等拆词后 'Cascadia Code' 前缀匹配；grid 默认字体栈以 "Geist Variable Tabular" 开头是 tier 3）：
            // 同档保持原选项顺序——Cascadia Code 预设在前，Fira Code 预设（'Fira Code', 'Cascadia Code', …）在后。
            Assert.Equal(["Cascadia Code", AppFonts.DisplayFontFamily(AppFonts.DefaultMonoFontFamily)], OptionTexts(app).Where(t => !t.StartsWith("使用", StringComparison.Ordinal)).ToList());
            Assert.Equal(AppFonts.DefaultDataGridFontFamily, app.Settings.TableFontFamily);
            ClickElement(app, OptionByText(app, "Cascadia Code"));
            Assert.Equal("'Cascadia Code', 'Cascadia Mono', " + AppFonts.DefaultMonoFallbackFonts, app.Settings.TableFontFamily);
            Assert.Contains("--dbx-data-grid-font-family: 'Cascadia Code'", app.AppRoot.InlineStyle);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Custom_color_input_updates_active_mode_and_reset_restores_defaults()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);
            app.Settings.ThemePalette = "custom";
            app.Platform.RunFrame();

            // 配色主题选择框始终在顶部网格内；自定义颜色字段紧随网格之后，位于滚动区域下方。
            Assert.Equal("custom", app.Settings.ThemePalette);
            Assert.Contains("自定义", SelectByLabel(app, "配色主题").TextContent);
            string key = AppTheme.CustomUiColorDefs[1].Key;
            Assert.Equal("foreground", key);
            string defaultValue = AppCustomUiColors.LightDefault.Get(key);
            Assert.Equal("#0a0a0a", defaultValue);

            // 5 个颜色输入按 CustomUiColorDefs 顺序排列（background/foreground/primary/border/sidebar）。
            var inputs = InputsInOrder(app, "td-settings__color-input");
            Assert.Equal(5, inputs.Count);
            Assert.Equal(AppTheme.CustomUiColorDefs.Select(d => AppCustomUiColors.LightDefault.Get(d.Key)), inputs.Select(i => i.Value));
            var lightLabels = app.All().Where(e => HasClass(e, "td-settings__label--small")).Select(e => e.TextContent.Trim()).ToList();
            Assert.Contains("正在编辑：浅色配色", lightLabels);
            Assert.DoesNotContain("正在编辑：深色配色", lightLabels);

            // 滚到前景色输入框（第 2 个）：先滚入视口再全选输入，值写入亮色配色并持久化。
            InputElement foregroundInput = InputsInOrder(app, "td-settings__color-input")[1];
            Assert.Equal("#0a0a0a", foregroundInput.Value);
            TypeIntoScrolled(app, foregroundInput, "#123456");
            Assert.Equal("#123456", foregroundInput.Value);
            Assert.Equal("#123456", app.Settings.CustomUiColors!.Get(key));
            Assert.Equal("#123456", AppServices.Core.Settings.Current.CustomUiColors!.Get(key));
            Assert.Null(app.Settings.CustomUiColorsDark);
            Assert.Contains("--" + key + ": rgb(18 52 86)", app.AppRoot.InlineStyle);
            Assert.Contains("--background: rgb(255 255 255)", app.AppRoot.InlineStyle);
            Assert.DoesNotContain("td-theme-soft", app.AppRoot.ClassName.Split(' '));

            // 非法 hex 被忽略（值与配色都不变）；重新渲染后输入框回到已保存的值。
            TypeIntoScrolled(app, foregroundInput, "not-a-color", assertValue: false);
            Assert.Equal("#123456", app.Settings.CustomUiColors!.Get(key));
            Assert.Equal("#123456", AppServices.Core.Settings.Current.CustomUiColors!.Get(key));
            Assert.Equal("#123456", InputsInOrder(app, "td-settings__color-input")[1].Value);

            // 深色模式编辑的是另一套（CustomUiColorsDark），输入框显示深色默认值。
            app.Shell.IsDark = true;
            app.Platform.RunFrame();
            Assert.Contains("正在编辑：深色配色", app.All().Where(e => HasClass(e, "td-settings__label--small")).Select(e => e.TextContent.Trim()).ToList());
            foregroundInput = InputsInOrder(app, "td-settings__color-input")[1];
            Assert.Equal("#d7d7db", foregroundInput.Value);
            TypeIntoScrolled(app, foregroundInput, "#abcdef");
            Assert.Equal("#abcdef", app.Settings.CustomUiColorsDark!.Get(key));
            Assert.Equal("#123456", app.Settings.CustomUiColors!.Get(key));
            Assert.Equal("#abcdef", AppServices.Core.Settings.Current.CustomUiColorsDark!.Get(key));
            Assert.Equal("#123456", AppServices.Core.Settings.Current.CustomUiColors!.Get(key));
            Assert.Contains("--foreground: rgb(171 205 239)", app.AppRoot.InlineStyle);

            // 恢复默认（配色主题为自定义时显示的颜色区按钮，不是页脚「恢复默认」）：dbx resetCustomUiColors
            // 把当前（深色）模式写为默认值（非 null），亮色自定义保留，配色主题保持 custom。
            string lightBefore = app.Settings.CustomUiColors!.Get(key);
            ClickButton(app, "恢复默认");
            Assert.Equal("custom", app.Settings.ThemePalette);
            Assert.Equal("system", app.Settings.Theme);
            Assert.Equal(lightBefore, app.Settings.CustomUiColors!.Get(key));
            Assert.Equal(AppCustomUiColors.DarkDefault, app.Settings.CustomUiColorsDark);
            Assert.Equal("#123456", app.Settings.CustomUiColors!.Get(key));
            Assert.Equal(AppCustomUiColors.DarkDefault, AppServices.Core.Settings.Current.CustomUiColorsDark);
            Assert.Equal("#123456", AppServices.Core.Settings.Current.CustomUiColors!.Get(key));
            Assert.Equal("#d7d7db", InputsInOrder(app, "td-settings__color-input")[1].Value);
            Assert.Contains("--foreground: rgb(215 215 219)", app.AppRoot.InlineStyle);
            Assert.Equal(defaultValue, AppCustomUiColors.LightDefault.Get(key));
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Settings_footer_reset_close_apply_and_disabled_apply_button()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);

            Element apply = Button(app, "应用");
            Assert.Contains("td-settings__action--disabled", apply.ClassName.Split(' '));

            app.Settings.Theme = "dark";
            app.Settings.Language = "en-US";
            app.Settings.ThemePalette = "custom";
            app.Settings.CornerStyle = "none";
            app.Settings.UiScale = 1.25;
            app.Settings.FontSmoothing = true;
            app.Settings.UiFontFamily = "Inter";
            app.Settings.TableFontFamily = "Consolas";
            app.Settings.Persist();
            app.Platform.RunFrame();
            Assert.False(app.Settings.Theme == "system");

            // 配色主题为 custom 时内容区顶部会多出同一文案的「恢复默认」（重置自定义颜色）按钮，按页脚定位。
            ClickFooterButton(app, "恢复默认");
            Assert.Equal("system", app.Settings.Theme);
            Assert.Equal("zh-CN", app.Settings.Language);
            Assert.Equal("pearl", app.Settings.ThemePalette);
            Assert.Equal("large", app.Settings.CornerStyle);
            Assert.Equal("", app.Settings.UiFontFamily);
            Assert.Equal("", app.Settings.TableFontFamily);
            Assert.Equal(1.0, app.Settings.UiScale);
            Assert.False(app.Settings.FontSmoothing);
            Assert.Null(app.Settings.CustomUiColors);
            Assert.Null(app.Settings.CustomUiColorsDark);
            AppSettings saved = AppServices.Core.Settings.Current;
            Assert.Equal("pearl", saved.ThemePalette);
            Assert.Equal("large", saved.CornerStyle);
            Assert.Equal(1.0, app.Root.Host!.RootFontScale);

            // 「关闭」同名按钮有两个：字体平滑开关（内容区）与页脚「关闭」。
            Element close = FooterButton(app, "关闭");
            Assert.Contains("td-settings__action", close.ClassName.Split(' '));
            ClickButton(app, close);
            Assert.Equal("welcome", app.Shell.ActiveView);

            OpenSettings(app);
            ClickButton(app, "应用并关闭");
            Assert.Equal("welcome", app.Shell.ActiveView);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Settings_category_and_search_update_view_state()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);
            Element active = app.All().First(e => HasClass(e, "td-settings__cat--active"));
            Assert.Equal("外观", active.TextContent.Trim());

            ClickButton(app, "编辑器");
            active = app.All().First(e => HasClass(e, "td-settings__cat--active"));
            Assert.Equal("编辑器", active.TextContent.Trim());

            TypeInto(app, "td-settings__search", "字体");
            InputElement search = app.All().OfType<InputElement>().First(e => HasClass(e, "td-settings__search"));
            Assert.Equal("字体", search.Value);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    // ---- 配置导入 / 导出 ----

    [Fact]
    public void Export_writes_settings_json_and_shows_toast()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);
            app.Settings.FontSize = 15;
            app.Settings.Theme = "dark";
            app.Settings.Persist();

            // 未排队文件时点击导出：静默返回（等同用户取消）。
            HeadlessStorageProvider storage = Storage(app);
            ClickButton(app, "导出");
            WaitFor(app, () => storage.SaveFileRequests.Count > 0);
            Assert.Single(storage.SaveFileRequests);
            Assert.DoesNotContain("配置已导出", app.RootElement.TextContent);

            HeadlessStorageFile target = storage.CreateTempFile("settings.json", "");
            storage.EnqueueSaveFile(target);
            ClickButton(app, "导出");
            WaitFor(app, () => app.RootElement.TextContent.Contains("配置已导出", StringComparison.Ordinal));
            Assert.Equal(2, storage.SaveFileRequests.Count);
            Assert.Equal(SettingsTransfer.BuildFilename(DateTime.Now), storage.SaveFileRequests[0].SuggestedFileName);
            Assert.Equal("json", storage.SaveFileRequests[0].DefaultExtension);

            string text = System.Text.Encoding.UTF8.GetString(target.ReadAllBytes());
            SettingsTransferParseResult parsed = SettingsTransfer.Parse(text);
            Assert.True(parsed.Ok, parsed.Reason + " " + parsed.Detail);
            Assert.Equal("dbx", SettingsTransfer.AppName);
            Assert.Contains("\"formatVersion\": 1", text);
            Assert.Contains("\"fontSize\": 15", text);
            Assert.Equal("dark", parsed.ThemeMode);
            Assert.Contains("fontSize", parsed.ImportedKeys);
            Assert.Contains("已导出", app.RootElement.TextContent);
            Assert.Contains("配置已导出", app.RootElement.TextContent);

            // 关闭设置页后 toast 清空（页脚「关闭」，非字体平滑开关）。
            ClickFooterButton(app, "关闭");
            Assert.Equal("welcome", app.Shell.ActiveView);
            Assert.DoesNotContain("配置已导出", app.RootElement.TextContent);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Import_valid_file_shows_confirmation_dialog_then_merges_settings()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);
            HeadlessStorageProvider storage = Storage(app);

            // 未排队文件：静默返回。
            ClickButton(app, "导入");
            WaitFor(app, () => storage.OpenFilesRequests.Count > 0);
            Assert.Single(storage.OpenFilesRequests);
            Assert.DoesNotContain("导入配置", app.RootElement.TextContent);

            var import = new AppSettings { FontSize = 18, EditorFontFamily = "Fira Code", DefaultPageSize = 500, Theme = "dark" };
            string json = SettingsTransfer.Serialize(import, "1.2.3", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
            HeadlessStorageFile file = storage.CreateTempFile("my-backup.json", json);
            storage.EnqueueOpenFile(file);
            ClickButton(app, "导入");
            WaitFor(app, () => app.RootElement.TextContent.Contains("导入配置", StringComparison.Ordinal));

            // 确认模态框：文件 / 来源应用版本 / 包含。
            string text = app.RootElement.TextContent;
            Assert.Contains("导入配置", text);
            Assert.Contains("my-backup.json", text);
            Assert.Contains("来源应用版本", text);
            Assert.Contains("1.2.3", text);
            Assert.Contains("包含", text);
            Assert.Contains("外观", text);
            Assert.Contains("编辑器", text);
            Assert.Contains("数据", text);
            Assert.NotEqual(18.0, app.Settings.FontSize);

            ClickButton(app, "载入设置");
            Assert.DoesNotContain("导入配置", app.RootElement.TextContent);
            Assert.Equal(18.0, app.Settings.FontSize);
            Assert.Equal("Fira Code", app.Settings.EditorFontFamily);
            Assert.Equal(500, app.Settings.DefaultPageSize);
            Assert.Equal("dark", app.Settings.Theme);
            Assert.True(app.Shell.IsDark);
            AppSettings saved = AppServices.Core.Settings.Current;
            Assert.Equal(18.0, saved.FontSize);
            Assert.Equal(500, saved.DefaultPageSize);
            Assert.Equal("dark", saved.Theme);
            Assert.Contains("已载入设置", app.RootElement.TextContent);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Import_dialog_cancel_keeps_settings_unchanged()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);
            HeadlessStorageProvider storage = Storage(app);
            double before = app.Settings.FontSize;
            storage.EnqueueOpenFile(storage.CreateTempFile("a.json", SettingsTransfer.Serialize(new AppSettings { FontSize = 22 })));
            ClickButton(app, "导入");
            WaitFor(app, () => app.RootElement.TextContent.Contains("导入配置", StringComparison.Ordinal));
            ClickButton(app, "取消");
            Assert.DoesNotContain("导入配置", app.RootElement.TextContent);
            Assert.Equal(before, app.Settings.FontSize);
            Assert.Equal(before, AppServices.Core.Settings.Current.FontSize);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    public static IEnumerable<object[]> InvalidImportCases => new[]
    {
        new object[] { "not json", "文件不是有效的 JSON 配置文件。" },
        new object[] { "{\"formatVersion\":2,\"settings\":{}}", "配置文件格式版本不受支持：v2，当前支持 v1。" },
        new object[] { "[]", "配置文件结构不正确，无法导入。" },
        new object[] { "{\"formatVersion\":1,\"settings\":{}}", "配置文件中没有可导入的设置。" },
        new object[] { "{\"formatVersion\":1,\"settings\":{\"editor\":{\"fontSize\":\"big\"}}}", "配置文件包含无效字段，已取消导入：fontSize" },
        new object[] { "{\"formatVersion\":1,\"settings\":{\"appearance\":{\"themeMode\":\"blue\"}}}", "配置文件包含无效字段，已取消导入：appearance.themeMode" },
    };

    [Theory]
    [MemberData(nameof(InvalidImportCases))]
    public void Import_invalid_file_shows_error_toast_without_dialog(string json, string expectedToast)
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);
            HeadlessStorageProvider storage = Storage(app);
            storage.EnqueueOpenFile(storage.CreateTempFile("bad.json", json));
            ClickButton(app, "导入");
            WaitFor(app, () => app.All().Any(e => HasClass(e, "td-toast")));
            Assert.DoesNotContain("导入配置", app.RootElement.TextContent);
            Assert.Contains(expectedToast, ElementText(app));
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Import_oversized_file_shows_too_large_toast()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenSettings(app);
            HeadlessStorageProvider storage = Storage(app);
            byte[] big = new byte[SettingsTransfer.MaxFileBytes + 1];
            Array.Fill(big, (byte)' ');
            storage.EnqueueOpenFile(storage.CreateTempFile("big.json", big));
            ClickButton(app, "导入");
            WaitFor(app, () => app.All().Any(e => HasClass(e, "td-toast")));
            Assert.DoesNotContain("导入配置", app.RootElement.TextContent);
            Assert.Contains("配置文件过大，最大支持 5 MB。", ElementText(app));
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    static string ElementText(HeadlessApp app)
    {
        Element toast = app.All().FirstOrDefault(e => HasClass(e, "td-toast")) ?? app.AppRoot;
        return toast.TextContent;
    }
}
