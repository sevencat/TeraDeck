namespace TeraDeck.Core.Models;

/// <summary>分屏方向。</summary>
public enum SplitAxis
{
    Horizontal,
    Vertical,
}

/// <summary>布局树节点：叶子是单个窗格，内部分裂节点把区域按比例切成两块（与 motty 的 Layout/Deck 同构）。</summary>
public abstract record LayoutNode
{
    public sealed record Leaf(Guid PaneId) : LayoutNode;

    public sealed record Split(SplitAxis Axis, double Ratio, LayoutNode First, LayoutNode Second) : LayoutNode;
}

/// <summary>一个标签页内的窗格布局。</summary>
public sealed record WorkspaceTab(string Id, string Title, LayoutNode Layout);

/// <summary>上次打开的工作区：标签列表 + 当前激活标签。</summary>
public sealed record WorkspaceLayout(IReadOnlyList<WorkspaceTab> Tabs, string? ActiveTabId);
