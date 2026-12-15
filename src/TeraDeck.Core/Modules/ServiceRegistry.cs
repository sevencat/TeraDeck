using System.Diagnostics.CodeAnalysis;
using TeraDeck.Core.Connections.Sessions;
using TeraDeck.Core.Database;
using TeraDeck.Core.Terminal;

namespace TeraDeck.Core.Modules;

/// <summary>可被模块注册的服务容器。注册阶段完成后冻结为只读的 <see cref="IServiceProvider"/>。</summary>
public sealed class ServiceRegistry : IServiceProvider, IServiceRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<Type, Func<IServiceProvider, object>> _factories = [];
    private readonly Dictionary<Type, object> _instances = [];
    private bool _frozen;

    public DriverRegistry Drivers { get; } = new();

    public IReadOnlyList<ITerminalBackendFactory> TerminalBackends => _terminalBackends;
    private readonly List<ITerminalBackendFactory> _terminalBackends = [];

    public IReadOnlyList<ISessionFactory> SessionFactories => _sessionFactories;
    private readonly List<ISessionFactory> _sessionFactories = [];

    public void AddSingleton<T>(T instance) where T : class
    {
        ArgumentNullException.ThrowIfNull(instance);
        lock (_gate)
        {
            ThrowIfFrozen();
            if (_instances.ContainsKey(typeof(T)) || _factories.ContainsKey(typeof(T)))
                throw new ModuleCompositionException($"服务 {typeof(T).FullName} 已注册，不能重复注册。");
            _instances[typeof(T)] = instance;
        }
    }

    public void AddSingleton<T>(Func<IServiceProvider, T> factory) where T : class
    {
        ArgumentNullException.ThrowIfNull(factory);
        lock (_gate)
        {
            ThrowIfFrozen();
            if (_instances.ContainsKey(typeof(T)) || _factories.ContainsKey(typeof(T)))
                throw new ModuleCompositionException($"服务 {typeof(T).FullName} 已注册，不能重复注册。");
            _factories[typeof(T)] = provider => factory(provider);
        }
    }

    public void AddDatabaseDriver(IDatabaseDriver driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ThrowIfFrozen();
        Drivers.Register(driver);
    }

    public void AddTerminalBackend(ITerminalBackendFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ThrowIfFrozen();
        _terminalBackends.Add(factory);
    }

    public void AddSessionFactory(ISessionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ThrowIfFrozen();
        _sessionFactories.Add(factory);
    }

    /// <summary>结束注册阶段：此后任何注册调用都会失败。</summary>
    public void Freeze() => _frozen = true;

    public T GetRequiredService<T>() where T : class
    {
        if (TryGetService<T>(out T? service) && service is not null)
            return service;

        throw new InvalidOperationException($"服务 {typeof(T).FullName} 未注册。");
    }

    public bool TryGetService<T>([NotNullWhen(true)] out T? service) where T : class
    {
        lock (_gate)
        {
            if (_instances.TryGetValue(typeof(T), out object? existing))
            {
                service = (T)existing;
                return true;
            }

            if (!_factories.TryGetValue(typeof(T), out Func<IServiceProvider, object>? factory))
            {
                service = null!;
                return false;
            }

            object value = factory(this);
            _instances[typeof(T)] = value;
            _factories.Remove(typeof(T));
            service = (T)value;
            return true;
        }
    }

    private void ThrowIfFrozen()
    {
        if (_frozen)
            throw new ModuleCompositionException("模块注册阶段已结束，不能再调用 IServiceRegistry。");
    }
}
