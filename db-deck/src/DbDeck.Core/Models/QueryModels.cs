namespace DbDeck.Core.Models;

/// <summary>查询消息（服务端 notice / warning / 驱动消息，对应 dbx <c>QueryMessage</c>）。</summary>
public sealed record QueryMessage
{
    public string Level { get; init; } = "info";

    public string Text { get; init; } = "";

    public string Code { get; init; } = "";
}

/// <summary>大值延迟加载单元格（对应 dbx <c>LargeValueCell</c>）。</summary>
public sealed record LargeValueCell
{
    public int Row { get; init; }

    public int Column { get; init; }

    public string SizeLabel { get; init; } = "";
}

/// <summary>行定位键（数据编辑用，对应 dbx <c>OriginalKeyCell</c>）。</summary>
public sealed record OriginalKeyCell
{
    public int Column { get; init; }

    public string Value { get; init; } = "";
}

/// <summary>
/// 查询结果（对应 dbx <c>QueryResult</c>，字段保持同名以 1:1 对齐前端）。
/// <c>Rows</c> 每个元素对应一行，单元格为字符串/null；数值/布尔等信息保存在 <c>ColumnTypes</c>。
/// </summary>
public sealed class QueryResult
{
    public List<string> Columns { get; init; } = new();

    public List<string> ColumnTypes { get; init; } = new();

    public List<bool> ColumnSortables { get; init; } = new();

    public List<List<string?>> Rows { get; init; } = new();

    /// <summary>原始值（保留数值类型，用于复制/导出时区分数字与字符串）。</summary>
    public List<List<object?>> RawRows { get; init; } = new();

    public long AffectedRows { get; set; }

    public double ExecutionTimeMs { get; set; }

    public bool Truncated { get; set; }

    public string? SessionId { get; set; }

    public bool HasMore { get; init; }

    public List<LargeValueCell> DeferredLargeValueCells { get; init; } = new();

    public List<int> SpatialColumns { get; init; } = new();

    public List<OriginalKeyCell> RawKeyCells { get; init; } = new();

    public List<QueryMessage> Messages { get; init; } = new();

    public double ServerExecuteTimeUs { get; init; }

    public List<double> QueryTimingsMs { get; init; } = new();

    public string? ElasticsearchRawBody { get; init; }

    public string? Statement { get; init; }

    public int Page { get; init; }

    public int PageSize { get; init; }
}

/// <summary>数据库信息（对应 dbx <c>DatabaseInfo</c>）。</summary>
public sealed record DatabaseInfo
{
    public string Name { get; init; } = "";

    public string? Charset { get; init; }

    public string? Comment { get; init; }

    public bool IsSystem { get; init; }
}

public sealed record SchemaInfo
{
    public string Name { get; init; } = "";

    public string? Owner { get; init; }
}

/// <summary>对象浏览器节点类型（dbx <c>ObjectSourceKind</c> 等）。</summary>
public enum TreeNodeKind
{
    Connection,
    Database,
    Schema,
    Folder,
    Table,
    View,
    Function,
    Procedure,
    Trigger,
    Index,
    Column,
    Key,
    Sequence,
    Object,
}

public sealed record TreeItem
{
    public string Id { get; init; } = "";

    public string Label { get; init; } = "";

    public TreeNodeKind Kind { get; init; }

    public string? ConnectionId { get; init; }

    public string? Database { get; init; }

    public string? Schema { get; init; }

    public string? ObjectName { get; init; }

    public bool HasChildren { get; init; } = true;

    public bool IsSystem { get; init; }

    public string? Comment { get; init; }

    public Dictionary<string, string> Meta { get; init; } = new();
}

/// <summary>表信息（对应 dbx <c>TableInfo</c>）。</summary>
public sealed record TableInfo
{
    public string Name { get; init; } = "";

    public string? Schema { get; init; }

    public string? Database { get; init; }

    public string? Type { get; init; }

    public string? Comment { get; init; }

    public long? RowCount { get; init; }

    public string? Engine { get; init; }

    public string? Collation { get; init; }
}

/// <summary>列信息（对应 dbx <c>ColumnInfo</c>）。</summary>
public sealed record ColumnInfo
{
    public string Name { get; init; } = "";

    public string Type { get; init; } = "";

    public bool Nullable { get; init; } = true;

    public string? DefaultValue { get; init; }

    public bool IsPrimaryKey { get; init; }

    public bool IsUnique { get; init; }

    public bool IsAutoIncrement { get; init; }

    public int? MaxLength { get; init; }

    public int? NumericPrecision { get; init; }

    public int? NumericScale { get; init; }

    public string? Charset { get; init; }

    public List<string> EnumValues { get; init; } = new();

    public string? Comment { get; init; }

    public int OrdinalPosition { get; init; }
}

public sealed record IndexInfo
{
    public string Name { get; init; } = "";

    public List<string> Columns { get; init; } = new();

    public bool IsUnique { get; init; }

    public bool IsPrimary { get; init; }

    public string? Type { get; init; }

    public string? Comment { get; init; }
}

public sealed record ForeignKeyInfo
{
    public string Name { get; init; } = "";

    public List<string> Columns { get; init; } = new();

    public string ReferencedTable { get; init; } = "";

    public string? ReferencedSchema { get; init; }

    public List<string> ReferencedColumns { get; init; } = new();

    public string? OnDelete { get; init; }

    public string? OnUpdate { get; init; }
}

/// <summary>表结构完整信息（对应 dbx 表结构编辑页）。</summary>
public sealed record TableSchemaInfo
{
    public TableInfo Table { get; init; } = new();

    public List<ColumnInfo> Columns { get; init; } = new();

    public List<IndexInfo> Indexes { get; init; } = new();

    public List<ForeignKeyInfo> ForeignKeys { get; init; } = new();

    public string? CreateSql { get; init; }
}

/// <summary>SQL 语句结果（多语句执行时逐条返回）。</summary>
public sealed record SqlStatementResult
{
    public string Statement { get; init; } = "";

    public QueryResult? Result { get; init; }

    public string? Error { get; init; }

    public bool Success { get; init; }
}
