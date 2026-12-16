using System.Diagnostics.CodeAnalysis;

namespace DbDeck.Core.Kernel;

/// <summary>简陋的 DI 容器：按类型注册单例或工厂，构建期冻结。</summary>
public sealed class ServiceRegistry
{
    private readonly Dictionary<Type, object> _singletons = new();
    private readonly Dictionary<Type, Func<ServiceRegistry, object>> _factories = new();
    private bool _frozen;

    public bool IsFrozen => _frozen;

    public void AddSingleton<T>(T instance) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (_frozen) throw new InvalidOperationException("ServiceRegistry 已冻结，无法继续注册。");
        _singletons[typeof(T)] = instance;
    }

    public void AddSingleton<T>(Func<ServiceRegistry, T> factory) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (_frozen) throw new InvalidOperationException("ServiceRegistry 已冻结，无法继续注册。");
        _factories[typeof(T)] = registry => factory(registry);
    }

    public T Get<T>() where T : notnull
    {
        if (_singletons.TryGetValue(typeof(T), out object? existing)) return (T)existing;
        if (_factories.TryGetValue(typeof(T), out Func<ServiceRegistry, object>? factory))
        {
            object created = factory(this);
            _singletons[typeof(T)] = created;
            return (T)created;
        }
        throw new InvalidOperationException($"未注册的服务：{typeof(T).FullName}");
    }

    public bool TryGet<T>([NotNullWhen(true)] out T? service) where T : notnull
    {
        try
        {
            service = Get<T>();
            return true;
        }
        catch (InvalidOperationException)
        {
            service = default;
            return false;
        }
    }

    public bool Contains<T>() => _singletons.ContainsKey(typeof(T)) || _factories.ContainsKey(typeof(T));

    public void Freeze() => _frozen = true;
}
