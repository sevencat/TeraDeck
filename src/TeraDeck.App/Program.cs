using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;
using AwAUI.UI;

namespace TeraDeck.App;

/// <summary>应用入口（组合根）。默认 GPU 渲染，<c>--software</c> 回退软件光栅。见 §8.1。</summary>
public static class Program
{
    public static int Main(string[] args)
    {
        bool preferGpu = Array.IndexOf(args, "--software") < 0;

        return AwAppBuilder.Create()
            .UsePlatformDetect()
            .UseGpuRenderer(preferGpu)
            .UseDefaultTextEngine()
            .ConfigureHost(host => host.UseFluentTheme())
            .Run<TeraDeckApplication>(args);
    }
}
