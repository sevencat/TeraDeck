using AwAUI.UI;
using TeraDeck.App.Stores;
using TeraDeck.Core.Logging;
using TeraDeck.Core.Modules;
using AwStores = global::AwAUI.UI.Stores;

namespace TeraDeck.App.Services;

/// <summary>组合根：先按模块装配 Core 服务，再把 UI 侧 Store 工厂注册到 AwAUI 的 <see cref="AwStores"/>。</summary>
public static class AppServices
{
    private static ServiceRegistry? s_core;

    public static ServiceRegistry Core =>
        s_core ?? throw new InvalidOperationException("AppServices.Initialize() 尚未调用。");

    public static ShellStore Shell => AwStores.Get<ShellStore>();

    public static TerminalStore Terminal => AwStores.Get<TerminalStore>();

    public static void Initialize()
    {
        if (s_core is not null) return;

        s_core = ModuleHost.Build(ModuleCatalog.CreateDefault(), NullLog.Instance);

        // UI 侧 Store：通过工厂延迟创建（零反射、AOT 安全）；在窗口根组件 Build 之前注册。
        AwStores.Register(() => new ShellStore());
        AwStores.Register(() => new TerminalStore());
    }

    public static void Shutdown()
    {
        s_core = null;
        AwStores.Clear();
    }
}
