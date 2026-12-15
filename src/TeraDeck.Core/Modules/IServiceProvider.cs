namespace TeraDeck.Core.Modules;

/// <summary>装配完成后的服务解析入口。全部为单例；未注册时 <see cref="GetRequiredService{T}"/> 直接抛错。</summary>
public interface IServiceProvider
{
    T GetRequiredService<T>() where T : class;

    bool TryGetService<T>([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out T? service) where T : class;
}
