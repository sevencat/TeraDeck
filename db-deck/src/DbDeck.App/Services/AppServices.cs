using System.Threading;
using AwAUI.Threading;
using AwAUI.UI;
using DbDeck.App.Stores;
using DbDeck.Core.Models;
using DbDeck.Core.Services;
using AwStores = global::AwAUI.UI.Stores;

namespace DbDeck.App.Services;

/// <summary>组合根：构建 Core 服务，并把 UI 侧 Store 工厂注册到 AwAUI 的 <see cref="AwStores"/>。</summary>
public static class AppServices
{
    private static CoreHost? s_core;
    private static readonly object s_gate = new();

    public static CoreHost Core =>
        s_core ?? throw new InvalidOperationException("AppServices.Initialize() 尚未调用。");

    public static bool IsInitialized => s_core is not null;

    public static ShellStore Shell => AwStores.Get<ShellStore>();

    public static ConnectionStore Connections => AwStores.Get<ConnectionStore>();

    public static ConnectionEditorStore Editor => AwStores.Get<ConnectionEditorStore>();

    public static QueryStore Query => AwStores.Get<QueryStore>();

    public static SettingsStore Settings => AwStores.Get<SettingsStore>();

    /// <summary>UI 线程调度器：优先当前线程登记的调度器（测试/无头场景），否则取进程级默认调度器。</summary>
    public static IDispatcher? UiDispatcher => Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;

    /// <summary>测试/无头场景替换 Core 的工厂；为 null 时使用 <see cref="CoreHost.CreateDefault"/>。</summary>
    public static Func<CoreHost>? CoreFactory { get; set; }

    private static IReadOnlyList<string>? s_systemFontNames;
    private static Task<IReadOnlyList<string>>? s_pendingSystemFontNames;
    private static Func<IReadOnlyList<string>>? s_systemFontLoader;
    private static readonly object s_fontGate = new();

    /// <summary>测试/可替换的系统字体来源；为 null 时使用 <see cref="SystemFontCatalog.ListFamilies"/>。</summary>
    public static Func<IReadOnlyList<string>>? SystemFontLoader
    {
        get => s_systemFontLoader;
        set
        {
            s_systemFontLoader = value;
            ResetSystemFontCache();
        }
    }

    /// <summary>
    /// dbx <c>loadSystemFontNames</c>：进程内缓存 + 共享挂起任务（<c>cachedSystemFontNames</c> / <c>pendingSystemFontNames</c>）。
    /// 失败时缓存为空列表。
    /// </summary>
    public static Task<IReadOnlyList<string>> LoadSystemFontNamesAsync()
    {
        lock (s_fontGate)
        {
            if (s_systemFontNames is { } cached) return Task.FromResult(cached);
            Func<IReadOnlyList<string>> loader = s_systemFontLoader ?? SystemFontCatalog.ListFamilies;
            s_pendingSystemFontNames ??= Task.Run<IReadOnlyList<string>>(() =>
            {
                IReadOnlyList<string> names;
                try { names = loader(); }
                catch { names = Array.Empty<string>(); }
                lock (s_fontGate)
                {
                    s_systemFontNames = names;
                    s_pendingSystemFontNames = null;
                }
                return names;
            });
            return s_pendingSystemFontNames;
        }
    }

    /// <summary>测试用：清空系统字体缓存。</summary>
    public static void ResetSystemFontCache()
    {
        lock (s_fontGate)
        {
            s_systemFontNames = null;
            s_pendingSystemFontNames = null;
        }
    }

    public static void Initialize()
    {
        lock (s_gate)
        {
            if (s_core is not null) return;

            CoreHost core = CoreFactory is { } factory ? factory() : CoreHost.CreateDefault();
            s_core = core;

            // UI 侧 Store：通过工厂延迟创建（零反射、AOT 安全）；在窗口根组件 Build 之前注册。
            AwStores.Register(() => new ShellStore());
            AwStores.Register(() => new ConnectionStore());
            AwStores.Register(() => new ConnectionEditorStore());
            AwStores.Register(() => new QueryStore());
            AwStores.Register(() => new SettingsStore());

            AppSettings settings = core.Settings.Current;
            ShellStore shell = Shell;
            shell.Version = typeof(AppServices).Assembly.GetName().Version?.ToString(3) ?? shell.Version;
            shell.IsDark = AppTheme.ResolveAppThemeAppearance(AppTheme.NormalizeAppThemeMode(settings.Theme), shell.SystemPrefersDark) == "dark";
            shell.SidebarVisible = settings.SidebarVisible;

            Connections.LoadFromCore();
            Settings.LoadFromCore();
            Query.LoadSavedSql();
            Query.DataPageSize = settings.DefaultPageSize > 0 ? settings.DefaultPageSize : 100;
            shell.SetStatus("就绪");
        }
    }

    public static void Shutdown()
    {
        CoreHost? core;
        lock (s_gate)
        {
            core = s_core;
            s_core = null;
        }
        AwStores.Clear();
        if (core is not null)
        {
            try { core.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        }
    }
}
