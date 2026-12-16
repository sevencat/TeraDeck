using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.UI;
using DbDeck.App.Services;

namespace DbDeck.App;

/// <summary>AwAUI 应用生命周期：在窗口创建前装配 Core 与 UI Stores。</summary>
public sealed class DbDeckApplication : Application
{
    /// <summary>默认窗口尺寸；Headless 测试复用同一组值。</summary>
    public static readonly Size DefaultWindowSize = new(1024, 640);
    public const int MinWindowWidth = 800;
    public const int MinWindowHeight = 520;

    public override void OnFrameworkInitializationCompleted()
    {
        AppServices.Initialize();

        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                desktop.MainWindow = new Window(new WindowOptions
                {
                    Title = AppServices.Shell.Title,
                    Size = DefaultWindowSize,
                    MinWidth = MinWindowWidth,
                    MinHeight = MinWindowHeight,
                })
                {
                    Content = new App(),
                };
                break;

            case SingleViewApplicationLifetime singleView:
                singleView.MainView = new App();
                break;
        }
    }

    public override void OnExit(int exitCode)
    {
        AppServices.Shutdown();
        base.OnExit(exitCode);
    }
}
