using AwAUI.UI;
using TeraDeck.App.Services;
using Xunit;

namespace TeraDeck.App.HeadlessTests;

// Headless 应用的 AppServices 使用进程级静态单例（AwAUI Stores.Default），多个 HeadlessApp 不能并行。
[Collection("headless-app")]
public sealed class ShellTests
{
    static bool HasClass(Element e, string cls) => e.ClassName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls);

    [Fact]
    public void Defaults_to_light_theme_and_renders_all_toolbar_buttons()
    {
        using var app = new HeadlessApp((int)TeraDeckApplication.DefaultWindowSize.Width, (int)TeraDeckApplication.DefaultWindowSize.Height);

        Assert.Equal(new AwAUI.Size(1024, 640), new AwAUI.Size(app.AppRoot.BoundingRect.Width, app.AppRoot.BoundingRect.Height));
        Assert.False(app.Shell.IsDark);
        Assert.False(HasClass(app.AppRoot, "td-dark"), app.AppRoot.ClassName);

        string? dir = Environment.GetEnvironmentVariable("TERADECK_HEADLESS_SHOTS");
        if (!string.IsNullOrWhiteSpace(dir))
            app.SavePng(Path.Combine(dir, "light.png"));

        var actions = app.All().Single(e => HasClass(e, "q-toolbar__actions"));
        var buttons = actions.Children.Where(c => HasClass(c, "td-toolbar-btn")).ToList();
        Assert.True(buttons.Count == 2, "工具栏按钮数不符:\n" + app.Dump());
        var toolbar = app.All().Single(e => HasClass(e, "q-toolbar"));

        var bounds = toolbar.BoundingRect;
        foreach (var b in buttons)
        {
            var r = b.BoundingRect;
            Assert.True(r.Width > 0 && r.Height > 0, $"按钮尺寸为 0: {b.TextContent} {r}");
            Assert.True(r.Right <= bounds.Right + 0.5, $"按钮超出工具栏右边界: {b.TextContent} {r} > {bounds}");
            Assert.True(r.Left >= bounds.Left - 0.5, $"按钮超出工具栏左边界: {b.TextContent} {r} < {bounds}");
        }
    }

    [Fact]
    public void Toggle_dark_switches_root_class_and_label()
    {
        using var app = new HeadlessApp();
        var toggle = () => HeadlessApp.ToolbarButton(app, app.Shell.IsDark ? "☀" : "☾");
        var toDark = toggle();
        Assert.Contains("暗色", toDark.TextContent);

        app.Click(toDark);

        Assert.True(app.Shell.IsDark);
        Assert.True(HasClass(app.AppRoot, "td-dark"), app.AppRoot.ClassName);
        var toLight = toggle();
        Assert.Contains("亮色", toLight.TextContent);

        string? dir = Environment.GetEnvironmentVariable("TERADECK_HEADLESS_SHOTS");
        if (!string.IsNullOrWhiteSpace(dir))
            app.SavePng(Path.Combine(dir, "dark.png"));

        app.Click(toLight);
        Assert.False(app.Shell.IsDark);
        Assert.False(HasClass(app.AppRoot, "td-dark"), app.AppRoot.ClassName);
    }

    [Fact]
    public void Sidebar_toggle_and_welcome_actions_update_store()
    {
        using var app = new HeadlessApp();
        Assert.True(app.Shell.SidebarVisible);
        Assert.Contains(app.All(), e => HasClass(e, "q-drawer"));

        app.Click(HeadlessApp.ToolbarButton(app, "侧边栏"));
        Assert.False(app.Shell.SidebarVisible);
        Assert.DoesNotContain(app.All(), e => HasClass(e, "q-drawer"));

        app.Click(HeadlessApp.ToolbarButton(app, "侧边栏"));
        Assert.True(app.Shell.SidebarVisible);

        app.Click(app.FirstClickableByText("新建终端标签"));
        Assert.Equal("terminal", app.Shell.ActiveView);

        app.Click(app.FirstClickableByText("新建数据库标签"));
        Assert.Equal("database", app.Shell.ActiveView);

        app.Click(app.All().First(e => e.ClassName.Split(' ').Contains("q-item") && e.TextContent.Trim() == "欢迎"));
        Assert.Equal("welcome", app.Shell.ActiveView);
    }
}
