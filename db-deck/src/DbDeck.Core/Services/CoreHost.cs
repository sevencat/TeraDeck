using DbDeck.Core.ConnectionTypes;
using DbDeck.Core.Drivers;
using DbDeck.Core.Kernel;
using DbDeck.Core.Persistence;

namespace DbDeck.Core.Services;

/// <summary>Core 组合根：构建驱动注册表、状态库与各服务，并注册到 <see cref="ServiceRegistry"/>。</summary>
public sealed class CoreHost : IAsyncDisposable
{
    public ServiceRegistry Services { get; }
    public DriverRegistry Drivers { get; }
    public ConnectionManager Connections { get; }
    public QueryExecutor Queries { get; }
    public QueryCancelRegistry RunningQueries { get; }
    public SettingsService Settings { get; }
    public HistoryService History { get; }
    public SavedSqlService SavedSql { get; }
    public ConnectionTypeRegistry ConnectionTypes { get; }
    public StateStore State { get; }
    public AppPaths Paths { get; }

    private CoreHost(ServiceRegistry services, DriverRegistry drivers, ConnectionManager connections, QueryExecutor queries,
        QueryCancelRegistry runningQueries, SettingsService settings, HistoryService history, SavedSqlService savedSql, ConnectionTypeRegistry connectionTypes,
        StateStore state, AppPaths paths)
    {
        Services = services;
        Drivers = drivers;
        Connections = connections;
        Queries = queries;
        RunningQueries = runningQueries;
        Settings = settings;
        History = history;
        SavedSql = savedSql;
        ConnectionTypes = connectionTypes;
        State = state;
        Paths = paths;
    }

    /// <summary>用真实数据目录构建（桌面运行）。</summary>
    public static CoreHost CreateDefault()
    {
        var paths = new AppPaths();
        StateStore state = new(paths);
        return Build(state, paths, services: null, drivers: null);
    }

    /// <summary>用内存状态库构建（测试/无头）。</summary>
    public static CoreHost CreateInMemory(StateStore? state = null, AppPaths? paths = null, ServiceRegistry? services = null, DriverRegistry? drivers = null)
    {
        StateStore store = state ?? StateStore.OpenInMemory();
        AppPaths p = paths ?? new AppPaths(Path.Combine(Path.GetTempPath(), "dbdeck-mem-" + Guid.NewGuid().ToString("N")));
        return Build(store, p, services, drivers);
    }

    private static CoreHost Build(StateStore state, AppPaths paths, ServiceRegistry? services, DriverRegistry? drivers)
    {
        services ??= new ServiceRegistry();
        drivers ??= new DriverRegistry();
        if (drivers.All.Count == 0)
        {
            drivers.Register(new SqliteDriver());
            drivers.Register(new MysqlDriver());
            drivers.Register(new PostgresDriver());
            drivers.Register(new SqlServerDriver());
            drivers.Register(new RedisDriver());
        }
        ConnectionTypeRegistry types = ConnectionTypeRegistry.Load();
        var connections = new ConnectionManager(drivers, state);
        var runningQueries = new QueryCancelRegistry();
        var queries = new QueryExecutor(connections, state, runningQueries);
        var settings = new SettingsService(state);
        var history = new HistoryService(state);
        var savedSql = new SavedSqlService(state);

        services.AddSingleton(paths);
        services.AddSingleton(state);
        services.AddSingleton(drivers);
        services.AddSingleton(types);
        services.AddSingleton(connections);
        services.AddSingleton(runningQueries);
        services.AddSingleton(queries);
        services.AddSingleton(settings);
        services.AddSingleton(history);
        services.AddSingleton(savedSql);
        services.Freeze();

        return new CoreHost(services, drivers, connections, queries, runningQueries, settings, history, savedSql, types, state, paths);
    }

    public async ValueTask DisposeAsync()
    {
        try { await Connections.DisposeAsync().ConfigureAwait(false); } catch { }
        try { State.Dispose(); } catch { }
    }
}
