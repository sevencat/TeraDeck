using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using TeraDeck.App.Services;
using TeraDeck.App.Stores;
using Xunit;

namespace TeraDeck.App.HeadlessTests;

// Headless 应用的 AppServices 使用进程级静态单例（AwAUI Stores.Default），多个 HeadlessApp 不能并行。
[Collection("headless-app")]
public sealed class TerminalTests
{
    static bool HasClass(Element e, string cls) => e.ClassName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls);

    static TerminalStore OpenTerminal(HeadlessApp app)
    {
        app.Click(app.FirstClickableByText("新建终端标签"));
        Assert.Equal("terminal", app.Shell.ActiveView);
        return AppServices.Terminal;
    }

    static void SaveShot(HeadlessApp app, string name)
    {
        string? dir = Environment.GetEnvironmentVariable("TERADECK_HEADLESS_SHOTS");
        if (!string.IsNullOrWhiteSpace(dir)) app.SavePng(Path.Combine(dir, name));
    }

    [Fact]
    public void Terminal_view_renders_canvas_and_shell_output()
    {
        using var app = new HeadlessApp();
        TerminalStore store = OpenTerminal(app);

        Assert.Contains(app.All(), e => HasClass(e, "td-terminal"));
        var surface = app.All().First(e => HasClass(e, "td-terminal__surface"));
        Assert.True(surface.BoundingRect.Width > 100 && surface.BoundingRect.Height > 100, surface.BoundingRect.ToString());

        try
        {
            app.WaitUntil(() => store.IsRunning && store.ScreenText.Trim().Length > 0, 4000);
        }
        catch (TimeoutException)
        {
            string errs = string.Join(" || ", app.UnhandledErrors.Select(e => e.GetType().Name + ": " + e.Message + "\n" + e.StackTrace));
            Assert.Fail($"DIAG IsRunning={store.IsRunning} Status={store.Status} Cols={store.Columns} Rows={store.Rows} Cursor={store.Emulator.Cursor} Text='{store.DescribeScreen()}' Errors={errs}");
        }

        // 首帧测量后网格应已按表面积重算。
        Assert.True(store.Columns != 80 || store.Rows != 24 || store.ScreenText.Length > 0,
            $"Columns={store.Columns} Rows={store.Rows} Text={store.ScreenText}");
        Assert.Equal(store.Emulator.Columns, store.Columns);
        Assert.Equal(store.Emulator.Rows, store.Rows);
        Assert.True(store.Columns >= 40 && store.Rows >= 10, $"Columns={store.Columns} Rows={store.Rows}");
        SaveShot(app, "terminal.png");
    }

    [Fact]
    public void Typing_echo_and_scroll_resize_work()
    {
        using var app = new HeadlessApp();
        TerminalStore store = OpenTerminal(app);
        app.WaitUntil(() => store.IsRunning, 20000);
        Thread.Sleep(1500);
        for (int i = 0; i < 5; i++) app.Platform.RunFrame();
        string errs0 = string.Join(" || ", app.UnhandledErrors.Select(e => e.GetType().Name + ": " + e.Message + "\n" + e.StackTrace));
        Assert.True(store.ScreenText.Trim().Length > 0, $"DIAG Status={store.Status} Cols={store.Columns} Rows={store.Rows} Cursor={store.Emulator.Cursor} Errors={errs0} Text='{store.DescribeScreen()}'");

        // 等 shell 就绪（光标可见表示提示符已绘出）。
        app.WaitUntil(() => store.Emulator.Cursor.Visible, 10000);
        Assert.True(store.IsFocused, "画布未获得焦点");
        Assert.NotNull(app.Window.HeadlessTextInput.Client);

        string marker = "M1-OK-" + Guid.NewGuid().ToString("N")[..6];
        app.Window.TypeText("echo " + marker);
        app.Window.TypeKey(PhysicalKey.Enter);
        try
        {
            app.WaitUntil(() => store.ScreenText.Contains(marker, StringComparison.Ordinal), 8000);
        }
        catch (TimeoutException)
        {
            string errs = string.Join(" || ", app.UnhandledErrors.Select(e => e.GetType().Name + ": " + e.Message + "\n" + e.StackTrace));
            Assert.Fail($"DIAG Status={store.Status} Focus={store.IsFocused} Client={app.Window.HeadlessTextInput.Client != null} Errors={errs}\nText='{store.DescribeScreen()}'");
        }

        // 滚轮回滚：制造足够多历史行，再向上滚。
        app.Window.TypeText("1..40 | % { \"line-\" + $_ }");
        app.Window.TypeKey(PhysicalKey.Enter);
        app.WaitUntil(() => store.ScreenText.Contains("line-40", StringComparison.Ordinal), 15000);
        app.WaitUntil(() => store.ScrollbackCount >= 10, 10000);
        app.Window.TypeText("clear");
        app.Window.TypeKey(PhysicalKey.Enter);
        Thread.Sleep(500);
        app.Platform.RunFrame();

        var center = new Point(400, 300);
        app.Wheel(center, -3);
        Assert.True(store.ScrollOffset > 0, $"ScrollOffset={store.ScrollOffset} Scrollback={store.ScrollbackCount} Errors={string.Join(" || ", app.UnhandledErrors.Select(e => e.GetType().Name + ": " + e.Message))}");
        int scrolled = store.ScrollOffset;
        app.Wheel(center, 3);
        Assert.True(store.ScrollOffset < scrolled);

        // 滚到底后尺寸变化：列/行数随窗口改变。
        store.ScrollTo(0);
        int colsBefore = store.Columns;
        int rowsBefore = store.Rows;
        app.Window.Resize(new Size(820, 560), 1.0);
        app.Window.SendUserResize();
        for (int i = 0; i < 10; i++) app.Platform.RunFrame();
        Assert.True(store.Columns != colsBefore || store.Rows != rowsBefore,
            $"Columns={store.Columns} Rows={store.Rows} (before {colsBefore}x{rowsBefore})");
        Assert.Equal(store.Emulator.Columns, store.Columns);
        Assert.Equal(store.Emulator.Rows, store.Rows);
        SaveShot(app, "terminal-resized.png");
    }

    [Fact]
    public async Task Leaving_terminal_view_stops_session()
    {
        using var app = new HeadlessApp();
        TerminalStore store = OpenTerminal(app);
        app.WaitUntil(() => store.IsRunning, 20000);

        app.Click(app.All().First(e => HasClass(e, "q-item") && e.TextContent.Trim() == "欢迎"));
        Assert.Equal("welcome", app.Shell.ActiveView);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (store.IsRunning || store.Status != "已退出")
        {
            app.Platform.RunFrame();
            if (sw.ElapsedMilliseconds > 10000)
                Assert.Fail($"离开视图后会话未停止：IsRunning={store.IsRunning} Status={store.Status}");
            await Task.Delay(10);
        }
    }

    [Fact]
    public void Reentering_terminal_view_starts_new_session_and_exit_is_detected()
    {
        using var app = new HeadlessApp();
        TerminalStore store = OpenTerminal(app);
        app.WaitUntil(() => store.IsRunning, 20000);
        app.WaitUntil(() => store.Emulator.Cursor.Visible, 10000);
        var firstEmulator = store.Emulator;

        // 离开再进入：应结束旧会话并启动新会话（新模拟器实例）。
        app.Click(app.All().First(e => HasClass(e, "q-item") && e.TextContent.Trim() == "欢迎"));
        Assert.Equal("welcome", app.Shell.ActiveView);
        app.WaitUntil(() => !store.IsRunning, 10000);

        store = OpenTerminal(app);
        app.WaitUntil(() => store.IsRunning, 20000);
        Assert.NotSame(firstEmulator, store.Emulator);
        app.WaitUntil(() => store.Emulator.Cursor.Visible, 10000);
        Assert.True(store.IsFocused, "重新进入后画布未获得焦点");

        // 在 shell 中输入 exit，会话应被检测为已退出并可再次启动。
        app.Window.TypeText("exit");
        app.Window.TypeKey(PhysicalKey.Enter);
        app.WaitUntil(() => !store.IsRunning, 15000);
        Assert.Equal("已退出", store.Status);

        app.Click(app.All().First(e => HasClass(e, "q-item") && e.TextContent.Trim() == "欢迎"));
        Assert.Equal("welcome", app.Shell.ActiveView);
        store = OpenTerminal(app);
        app.WaitUntil(() => store.IsRunning, 20000);
        app.WaitUntil(() => store.Emulator.Cursor.Visible, 10000);
    }
}
