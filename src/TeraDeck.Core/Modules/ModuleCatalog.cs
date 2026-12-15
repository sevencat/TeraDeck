using TeraDeck.Core.Terminal;

namespace TeraDeck.Core.Modules;

/// <summary>内置模块清单（静态列出，禁止反射扫描）。新增插件/驱动/终端后端时在此加一行。</summary>
public static class ModuleCatalog
{
    public static IReadOnlyList<ITeraDeckModule> CreateDefault() =>
    [
        new LocalTerminalModule(),
        // 后续逐步加入：storage.config、terminal.wsl、terminal.ssh、database.sqlite、database.mysql
    ];
}
