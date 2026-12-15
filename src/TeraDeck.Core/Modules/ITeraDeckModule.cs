namespace TeraDeck.Core.Modules;

/// <summary>功能/插件单元。每个数据库驱动、终端后端或基础设施能力都由一个模块负责注册自己依赖的服务。</summary>
public interface ITeraDeckModule
{
    /// <summary>稳定模块 id，全局唯一，如 <c>database.sqlite</c>、<c>terminal.local</c>。</summary>
    string Id { get; }

    /// <summary>依赖的其他模块 id；无依赖时返回空。</summary>
    IReadOnlyList<string> DependsOn { get; }

    /// <summary>注册本模块提供的服务、驱动、终端后端或会话工厂。只做注册，不做 I/O。</summary>
    void Configure(IServiceRegistry services);
}
