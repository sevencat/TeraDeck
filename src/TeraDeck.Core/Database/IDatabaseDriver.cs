namespace TeraDeck.Core.Database;

/// <summary>数据库连接类型描述（UI 据此显示/禁用表单字段与操作按钮）。</summary>
public sealed record ConnectionTypeDescriptor(
    string Kind,
    string DisplayName,
    string FormKind,
    SqlCapabilities Capabilities);

/// <summary>数据库能力矩阵（见 §6.4）。</summary>
public readonly record struct SqlCapabilities(
    bool SupportsObjectsTree,
    bool SupportsMultipleStatements,
    bool SupportsTransactions,
    bool SupportsDataEdit,
    bool SupportsSchemas,
    bool SupportsTableDump,
    bool IsLocalFile)
{
    public static SqlCapabilities None { get; } = new(false, false, false, false, false, false, false);
}

/// <summary>SQL 方言：标识符引用、参数占位、分页、元数据 SQL（见 §6）。</summary>
public interface ISqlDialect
{
    string QuoteIdentifier(string identifier);
}

/// <summary>数据库驱动：一个驱动对应一种数据库（可作为另一驱动的方言/能力覆盖基类）。</summary>
public interface IDatabaseDriver
{
    ConnectionTypeDescriptor Descriptor { get; }

    ISqlDialect Dialect { get; }
}

/// <summary>按 Kind 注册的驱动表；由模块在注册阶段填充，禁止反射发现。</summary>
public sealed class DriverRegistry
{
    private readonly Dictionary<string, IDatabaseDriver> _drivers = new(StringComparer.Ordinal);

    public IReadOnlyCollection<IDatabaseDriver> All => _drivers.Values;

    public void Register(IDatabaseDriver driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        string kind = driver.Descriptor.Kind;
        if (string.IsNullOrWhiteSpace(kind))
            throw new ArgumentException("驱动 Descriptor.Kind 不能为空。", nameof(driver));
        if (!_drivers.TryAdd(kind, driver))
            throw new InvalidOperationException($"数据库驱动 Kind 重复：{kind}");
    }

    public bool TryGet(string kind, out IDatabaseDriver driver) => _drivers.TryGetValue(kind, out driver!);
}
