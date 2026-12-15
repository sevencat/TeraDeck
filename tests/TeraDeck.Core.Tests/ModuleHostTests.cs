using TeraDeck.Core.Database;
using TeraDeck.Core.Logging;
using TeraDeck.Core.Modules;
using TeraDeck.Core.Terminal;
using Xunit;

namespace TeraDeck.Core.Tests;

public sealed class ModuleHostTests
{
    private sealed class FakeModule(string id, params string[] dependsOn) : ITeraDeckModule
    {
        public string Id { get; } = id;

        public IReadOnlyList<string> DependsOn { get; } = dependsOn;

        public List<string> Configured { get; } = [];

        public Action<IServiceRegistry>? OnConfigure { get; init; }

        public void Configure(IServiceRegistry services)
        {
            Configured.Add(Id);
            OnConfigure?.Invoke(services);
        }
    }

    private sealed class FakeDriver : IDatabaseDriver
    {
        public ConnectionTypeDescriptor Descriptor { get; }

        public ISqlDialect Dialect => new FakeDialect();

        public FakeDriver(string kind) => Descriptor = new ConnectionTypeDescriptor(kind, kind, "", SqlCapabilities.None);

        private sealed class FakeDialect : ISqlDialect
        {
            public string QuoteIdentifier(string identifier) => identifier;
        }
    }

    [Fact]
    public void Configure_runs_dependencies_first()
    {
        var order = new List<string>();
        var a = new FakeModule("a");
        var b = new FakeModule("b", "a", "d");
        var d = new FakeModule("d");

        List<ITeraDeckModule> ordered = [.. ModuleHost.Order([b, a, d])];

        Assert.Equal(["a", "d", "b"], ordered.Select(m => m.Id));
    }

    [Fact]
    public void Rejects_duplicate_module_id()
    {
        var a = new FakeModule("a");
        var duplicate = new FakeModule("a");

        ModuleCompositionException ex = Assert.Throws<ModuleCompositionException>(() => ModuleHost.Order([a, duplicate]));
        Assert.Contains("重复", ex.Message);
    }

    [Fact]
    public void Rejects_missing_dependency()
    {
        var b = new FakeModule("b", "missing");

        ModuleCompositionException ex = Assert.Throws<ModuleCompositionException>(() => ModuleHost.Order([b]));
        Assert.Contains("missing", ex.Message);
    }

    [Fact]
    public void Rejects_cyclic_dependency()
    {
        var a = new FakeModule("a", "b");
        var b = new FakeModule("b", "a");

        ModuleCompositionException ex = Assert.Throws<ModuleCompositionException>(() => ModuleHost.Order([a, b]));
        Assert.Contains("循环", ex.Message);
    }

    [Fact]
    public void Modules_register_drivers_backends_and_services()
    {
        var driver = new FakeDriver("db.fake");
        var backend = new FakeTerminalBackendFactory();
        var marker = new object();

        var module = new FakeModule("database.fake")
        {
            OnConfigure = services =>
            {
                services.AddSingleton(marker);
                services.AddDatabaseDriver(driver);
                services.AddTerminalBackend(backend);
            },
        };

        ServiceRegistry services = ModuleHost.Build([module], NullLog.Instance);

        Assert.Same(marker, services.GetRequiredService<object>());
        Assert.True(services.Drivers.TryGet("db.fake", out IDatabaseDriver registered));
        Assert.Same(driver, registered);
        Assert.Same(backend, Assert.Single(services.TerminalBackends));
    }

    [Fact]
    public void Singleton_factories_are_lazy_and_cached()
    {
        int created = 0;
        var module = new FakeModule("factory")
        {
            OnConfigure = services => services.AddSingleton<ISqlDialect>(_ =>
            {
                created++;
                return new CountingDialect();
            }),
        };

        ServiceRegistry services = ModuleHost.Build([module]);

        Assert.Equal(0, created);
        ISqlDialect first = services.GetRequiredService<ISqlDialect>();
        ISqlDialect second = services.GetRequiredService<ISqlDialect>();
        Assert.Same(first, second);
        Assert.Equal(1, created);
    }

    [Fact]
    public void Rejects_duplicate_service_registration()
    {
        var module = new FakeModule("dup")
        {
            OnConfigure = services =>
            {
                services.AddSingleton("first");
                services.AddSingleton("second");
            },
        };

        Assert.Throws<ModuleCompositionException>(() => ModuleHost.Build([module]));
    }

    [Fact]
    public void Registry_is_frozen_after_build()
    {
        ServiceRegistry services = ModuleHost.Build([]);

        Assert.Throws<ModuleCompositionException>(() => services.AddSingleton("late"));
    }

    [Fact]
    public void Missing_service_throws()
    {
        ServiceRegistry services = ModuleHost.Build([]);

        Assert.False(services.TryGetService(out ISqlDialect? _));
        Assert.Throws<InvalidOperationException>(() => services.GetRequiredService<ISqlDialect>());
    }

    private sealed class CountingDialect : ISqlDialect
    {
        public string QuoteIdentifier(string identifier) => identifier;
    }

    private sealed class FakeTerminalBackendFactory : ITerminalBackendFactory
    {
        public string Kind => "fake";

        public ITerminalBackend Create() => throw new NotSupportedException();
    }
}
