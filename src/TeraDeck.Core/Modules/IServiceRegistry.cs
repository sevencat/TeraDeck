using TeraDeck.Core.Connections.Sessions;
using TeraDeck.Core.Database;
using TeraDeck.Core.Terminal;

namespace TeraDeck.Core.Modules;

/// <summary>模块在 <see cref="ITeraDeckModule.Configure"/> 中使用的注册表（无反射，AOT 安全）。</summary>
public interface IServiceRegistry
{
    /// <summary>注册已创建的单例。</summary>
    void AddSingleton<T>(T instance) where T : class;

    /// <summary>注册单例工厂；工厂在首次解析时调用。</summary>
    void AddSingleton<T>(Func<IServiceProvider, T> factory) where T : class;

    void AddDatabaseDriver(IDatabaseDriver driver);

    void AddTerminalBackend(ITerminalBackendFactory factory);

    void AddSessionFactory(ISessionFactory factory);
}
