using AwAUI;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using DbDeck.App.Services;
using DbDeck.App.Stores;

namespace DbDeck.App.HeadlessTests;

/// <summary>在 HeadlessPlatform 上挂载真实 <see cref="App"/>，提供指针点击与截图能力。</summary>
internal sealed class HeadlessApp : IDisposable
{
    public HeadlessPlatform Platform { get; }
    public HeadlessWindow Window { get; }
    public SoftwareRenderBackend Renderer { get; }
    public SingleViewApplicationLifetime Lifetime { get; }
    public UIRoot Root => Lifetime.Host!.Root;
    public Element RootElement => Root.RootElement;

    /// <summary>组件外壳（Host 包装节点）之下的真实应用根节点 <c>.td-app</c>。</summary>
    public Element AppRoot => All().First(e => e.ClassName.Contains("td-app", StringComparison.Ordinal));
    public ShellStore Shell => AppServices.Shell;
    public ConnectionStore Connections => AppServices.Connections;
    public ConnectionEditorStore Editor => AppServices.Editor;
    public QueryStore Query => AppServices.Query;
    public SettingsStore Settings => AppServices.Settings;

    /// <summary>导出所有元素（class、位图尺寸、文本），供诊断断言使用。</summary>
    public string Dump()
    {
        var sb = new System.Text.StringBuilder();
        void Walk(Element e, int depth)
        {
            sb.Append(new string(' ', depth * 2)).Append(e.GetType().Name).Append(" [").Append(e.ClassName).Append("] ");
            string t = e.TextContent.Replace("\r", "").Replace("\n", "⏎");
            if (t.Length > 60) t = t[..60];
            sb.Append(t).Append(" ").Append(e.BoundingRect).AppendLine();
            foreach (var c in e.Children) Walk(c, depth + 1);
        }
        Walk(RootElement, 0);
        return sb.ToString();
    }

    private readonly IDisposable _session;
    private readonly HostedApplication _sessionApplication;

    /// <summary>帧内未被错误边界捕获的异常（诊断用）。</summary>
    public List<Exception> UnhandledErrors { get; } = new();

    public HeadlessApp(int width = 1024, int height = 640)
    {
        Platform = new HeadlessPlatform { DefaultScale = 1 };
        // 与桌面宿主一致：登记进程级 UI 调度器，后台线程写入 Store 状态时封送回 UI 线程。
        Reactive.DefaultDispatcher = Platform.Dispatcher;
        Window = (HeadlessWindow)Platform.CreateWindow(new WindowOptions { Title = "DbDeck", Size = new Size(width, height) });
        Renderer = new SoftwareRenderBackend();
        Lifetime = new SingleViewApplicationLifetime(Window, Platform, Renderer, CreateTextEngine())
        {
            HostConfiguring = host => host.UseFluentTheme(),
        };
        _sessionApplication = new HostedApplication();
        _session = Lifetime.Attach(_sessionApplication, []);
        Root.UnhandledError += err => UnhandledErrors.Add(err.Exception);
        Platform.RunFrame();
    }

    public void Click(Element target)
    {
        var center = target.BoundingRect.Center;
        Window.SendPointer(new RawPointerEvent(RawPointerEventType.Move, PointerType.Mouse, 1, center, PointerButtons.None, PointerButtons.None, KeyModifiers.None, TimeSpan.Zero));
        Window.SendPointer(new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, center, PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.Zero));
        Window.SendPointer(new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, center, PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.Zero));
        Platform.RunFrame();
    }

    public void SavePng(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        PngCodec.Save(Window.Framebuffer!, path);
    }

    /// <summary>根元素下的当前元素树（先序遍历；不包含上一帧残留的旧根子树）。</summary>
    public IEnumerable<Element> All() => All(RootElement);

    /// <summary>按先序遍历（父节点在前、同级按屏幕 x/y 从左到右从上到下）枚举子树。</summary>
    public IEnumerable<Element> All(Element root) => Walk(root);

    static IEnumerable<Element> Walk(Element e)
    {
        yield return e;
        foreach (var child in e.Children)
            foreach (var d in Walk(child))
                yield return d;
    }

    public Element? FindByText(string text) =>
        All().FirstOrDefault(e => e.TextContent.Trim() == text && e.Id != null);

    /// <summary>文本完全匹配且最内层的元素（如按钮文字节点、菜单项标签）。</summary>
    public IReadOnlyList<Element> FindAllByText(string text) =>
        All().Where(e => e.TextContent.Trim() == text).OrderBy(e => e.TextContent.Length).ToList();

    /// <summary>自身文本（非子树聚合文本）完全匹配、且带有 class 的元素，如按钮文字节点或菜单项标签。</summary>
    public Element FirstClickableByText(string text) =>
        All().First(e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == text);

    public static Element ToolbarButton(HeadlessApp app, string labelFragment) =>
        app.All().First(e => e.ClassName.Contains("td-toolbar-btn", StringComparison.Ordinal) && e.TextContent.Contains(labelFragment, StringComparison.Ordinal));

    /// <summary>首次打开本地终端前的 shell 选择框：找到含指定文字的候选并点击。</summary>
    public void ChooseLocalShell(string textFragment)
    {
        Element? choice = All().FirstOrDefault(e =>
            e.ClassName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("td-shell-choice") &&
            e.TextContent.Contains(textFragment, StringComparison.Ordinal));
        if (choice is null) throw new InvalidOperationException("未找到 shell 选项：" + textFragment + "\n" + Dump());
        Click(choice);
    }

    public void Dispose()
    {
        // 只在创建宿主的线程上调用：会话的清理（清空 Application.Current）与渲染器都要求宿主线程。
        try { _session.Dispose(); } catch { }
        try { AppServices.Shutdown(); } catch { }
        Renderer.Dispose();
    }

    /// <summary>反复推进帧并适当休眠，直到条件成立或超时（用于等后台 shell 产生输出）。</summary>
    public void WaitUntil(Func<bool> condition, int timeoutMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Platform.RunFrame();
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"等待条件超时（{timeoutMs} ms）。");
            Thread.Sleep(5);
        }
    }

    /// <summary>发送鼠标滚轮（down&gt;0 向下/看更新的内容，down&lt;0 向上/看历史）。</summary>
    public void Wheel(Point position, float down)
    {
        Window.WheelNotches(position, down);
        Platform.RunFrame();
    }

    static TextEngine CreateTextEngine()
    {
        // 字体回退链：Segoe UI（拉丁）→ Segoe UI Symbol（☰/☾ 等符号）→ Microsoft YaHei / SimSun（中文）；等宽：Consolas。
        var fonts = new FontCollection();
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        foreach (string name in new[] { "segoeui.ttf", "seguisym.ttf", "msyh.ttc", "simsun.ttc", "arialuni.ttf", "consola.ttf", "cascadia.ttf" })
        {
            string file = Path.Combine(dir, name);
            if (File.Exists(file)) fonts.Register(File.ReadAllBytes(file));
        }
        foreach (string family in new[] { "sans-serif", "system-ui", "ui-sans-serif", "Roboto", "Segoe UI" })
            fonts.SetGenericFamily(family, "Segoe UI");
        fonts.SetGenericFamily("monospace", "Consolas");
        return new DefaultTextEngine(fonts);
    }

    /// <summary>与 <see cref="DbDeckApplication"/> 类似的单视图宿主；窗口尺寸由测试显式指定。</summary>
    private sealed class HostedApplication : Application
    {
        public override void OnFrameworkInitializationCompleted()
        {
            AppServices.Initialize();
            if (Lifetime is SingleViewApplicationLifetime singleView)
                singleView.MainView = new DbDeck.App.App();
        }

        public override void OnExit(int exitCode)
        {
            AppServices.Shutdown();
            base.OnExit(exitCode);
        }
    }
}
