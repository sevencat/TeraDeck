using DbDeck.Core.Models;

namespace DbDeck.Core.Drivers;

/// <summary>驱动会话能力（对应 dbx 的数据库连接池/连接）。</summary>
public interface IDatabaseSession : IAsyncDisposable
{
    string ConnectionId { get; }

    string ServerVersion { get; }

    bool IsConnected { get; }

    /// <summary>当前数据库（若驱动可变）。</summary>
    string CurrentDatabase { get; }

    /// <summary>切换当前数据库。</summary>
    Task UseDatabaseAsync(string database, CancellationToken cancellationToken = default);

    Task<QueryResult> ExecuteQueryAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>执行可能包含多条语句的 SQL，逐条返回结果。</summary>
    Task<List<SqlStatementResult>> ExecuteMultiAsync(string sql, QueryExecutionOptions? options = null, CancellationToken cancellationToken = default);

    Task<List<DatabaseInfo>> ListDatabasesAsync(CancellationToken cancellationToken = default);

    Task<List<SchemaInfo>> ListSchemasAsync(string? database, CancellationToken cancellationToken = default);

    Task<List<TableInfo>> ListTablesAsync(string? database, string? schema, CancellationToken cancellationToken = default);

    Task<List<TreeItem>> ListTableObjectsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default);

    Task<TableSchemaInfo> GetTableSchemaAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default);

    Task<List<ColumnInfo>> GetColumnsAsync(string? database, string? schema, string table, CancellationToken cancellationToken = default);

    Task<QueryResult> GetTableDataAsync(string? database, string? schema, string table, int limit, int offset, string? orderBy, string? where, CancellationToken cancellationToken = default);

    Task<long> CountTableRowsAsync(string? database, string? schema, string table, string? where, CancellationToken cancellationToken = default);

    /// <summary>更新单元格（按行定位键）。</summary>
    Task<long> UpdateCellAsync(string? database, string? schema, string table, string column, string? newValue, IReadOnlyDictionary<string, string?> keyColumns, CancellationToken cancellationToken = default);

    /// <summary>插入一行。</summary>
    Task<long> InsertRowAsync(string? database, string? schema, string table, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default);

    /// <summary>删除行（按定位键）。</summary>
    Task<long> DeleteRowsAsync(string? database, string? schema, string table, IReadOnlyList<IReadOnlyDictionary<string, string?>> keys, CancellationToken cancellationToken = default);

    /// <summary>修改表结构（新增/删除列等 DDL 语句）。</summary>
    Task ExecuteDdlAsync(string sql, CancellationToken cancellationToken = default);

    /// <summary>获取对象源码（视图、函数、存储过程等）。</summary>
    Task<string?> GetObjectSourceAsync(string? database, string? schema, string name, string kind, CancellationToken cancellationToken = default);

    /// <summary>EXPLAIN 语句。</summary>
    Task<QueryResult> ExplainAsync(string sql, CancellationToken cancellationToken = default);

    /// <summary>分页/游标会话结果获取（sessionId + hasMore）。</summary>
    Task<QueryResult?> FetchMoreAsync(string sessionId, CancellationToken cancellationToken = default);

    Task CloseQuerySessionAsync(string sessionId, CancellationToken cancellationToken = default);
}

public sealed record QueryExecutionOptions
{
    public int TimeoutSecs { get; init; }

    public int PageSize { get; init; }

    public string? Database { get; init; }

    public string? Schema { get; init; }

    public bool ReadOnly { get; init; }

    public long MaxRows { get; init; }
}

/// <summary>数据库驱动（对应 dbx 的 native 驱动 crate）。</summary>
public interface IDatabaseDriver
{
    /// <summary>驱动支持的 dbType（与描述符 dbType 一致）。</summary>
    string DbType { get; }

    /// <summary>驱动名（如 mysql / postgres / sqlite / redis ...）。</summary>
    string Name { get; }

    Task<ConnectionTestResult> TestConnectionAsync(ConnectionConfig config, CancellationToken cancellationToken = default);

    /// <summary>打开连接并返回会话。SSH 隧道等传输层由 core 在调用前配置好 <paramref name="endpoint"/>。</summary>
    Task<IDatabaseSession> ConnectAsync(ConnectionConfig config, ConnectionEndpoint endpoint, CancellationToken cancellationToken = default);
}

/// <summary>经传输层解析后的实际连接端点（SSH 隧道映射到本地端口后，驱动只认 endpoint）。</summary>
public sealed record ConnectionEndpoint
{
    public string Host { get; init; } = "";

    public int Port { get; init; }

    /// <summary>文件型数据库的本地文件路径。</summary>
    public string? FilePath { get; init; }

    /// <summary>隧道本地端口（用于诊断与释放）。</summary>
    public int LocalTunnelPort { get; init; }
}

/// <summary>驱动注册表：按 dbType / Name 查表分发（替代 dbx 的大量 match）。</summary>
public sealed class DriverRegistry
{
    readonly Dictionary<string, IDatabaseDriver> _byType = new(StringComparer.OrdinalIgnoreCase);
    readonly List<IDatabaseDriver> _all = new();

    public IReadOnlyList<IDatabaseDriver> All => _all;

    public void Register(IDatabaseDriver driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        if (!_byType.TryAdd(driver.DbType, driver))
            throw new InvalidOperationException($"驱动重复注册：{driver.DbType}");
        _all.Add(driver);
    }

    public IDatabaseDriver? Find(string dbType) =>
        _byType.TryGetValue(dbType ?? "", out IDatabaseDriver? d) ? d : null;

    public IDatabaseDriver? FindByDriverProfile(string dbType, string? driverProfile)
    {
        if (!string.IsNullOrWhiteSpace(driverProfile) && _byType.TryGetValue(driverProfile, out IDatabaseDriver? exact))
            return exact;
        return Find(dbType);
    }

    public IDatabaseDriver Get(string dbType) =>
        Find(dbType) ?? throw new NotSupportedException($"不支持的数据库类型：{dbType}");
}
