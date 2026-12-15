using AwAUI;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using TeraDeck.App.Services;
using TeraDeck.App.Stores;

namespace TeraDeck.App.HeadlessTests;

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

    /// <summary>帧内未被错误边界捕获的异常（诊断用）。</summary>
    public List<Exception> UnhandledErrors { get; } = new();

    public HeadlessApp(int width = 1024, int height = 640)
    {
        Platform = new HeadlessPlatform { DefaultScale = 1 };
        Window = (HeadlessWindow)Platform.CreateWindow(new WindowOptions { Title = "TeraDeck", Size = new Size(width, height) });
        Renderer = new SoftwareRenderBackend();
        Lifetime = new SingleViewApplicationLifetime(Window, Platform, Renderer, CreateTextEngine())
        {
            HostConfiguring = host => host.UseFluentTheme(),
        };
        _session = Lifetime.Attach(new HostedApplication(), []);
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

    public IEnumerable<Element> All()
    {
        var stack = new Stack<Element>();
        stack.Push(RootElement);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            yield return e;
            foreach (var child in e.Children) stack.Push(child);
        }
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

    public void Dispose()
    {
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

    /// <summary>与 <see cref="TeraDeckApplication"/> 类似的单视图宿主；窗口尺寸由测试显式指定。</summary>
    private sealed class HostedApplication : Application
    {
        public override void OnFrameworkInitializationCompleted()
        {
            AppServices.Initialize();
            if (Lifetime is SingleViewApplicationLifetime singleView)
                singleView.MainView = new App();
        }

        public override void OnExit(int exitCode)
        {
            AppServices.Shutdown();
            base.OnExit(exitCode);
        }
    }
}
