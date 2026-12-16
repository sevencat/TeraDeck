using AwAUI.UI;

namespace DbDeck.App.Stores;

/// <summary>主壳状态：标题、版本、主题、侧边栏折叠、当前激活视图。由组合根注册到 <see cref="Stores"/>。</summary>
public sealed partial class ShellStore : ReactiveStore
{
    [State("DbDeck")] public partial string Title { get; set; }

    [State("0.1.0-dev")] public partial string Version { get; set; }

    /// <summary>默认浅色主题；为 true 时根节点挂 <c>.td-dark</c> 并切换 Fluent Dark 变体。</summary>
    [State(false)] public partial bool IsDark { get; set; }

    [State(true)] public partial bool SidebarVisible { get; set; }

    /// <summary>当前激活视图：welcome / query / data / settings。</summary>
    [State("welcome")] public partial string ActiveView { get; set; }

    [State("就绪")] public partial string StatusText { get; set; }

    /// <summary>系统是否偏好深色（由平台设置同步）；仅当主题为 system 时参与 <see cref="IsDark"/> 解析。</summary>
    [State(false)] public partial bool SystemPrefersDark { get; set; }

    public void ToggleSidebar() => SidebarVisible = !SidebarVisible;

    public void ToggleDark() => IsDark = !IsDark;

    public void SelectView(string viewId) => ActiveView = viewId;

    public void SetStatus(string text) => StatusText = text;
}
