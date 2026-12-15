namespace TeraDeck.Core.Modules;

/// <summary>模块装配失败：重复 id、缺失依赖、循环依赖或重复注册服务。</summary>
public sealed class ModuleCompositionException : Exception
{
    public ModuleCompositionException(string message) : base(message) { }

    public ModuleCompositionException(string message, Exception inner) : base(message, inner) { }
}
