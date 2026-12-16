using DbDeck.Core.Models;

namespace DbDeck.Core.ConnectionTypes;

/// <summary>
/// 连接类型注册表：优先从 dbx <c>plugins/connection-types/*.yaml</c> 读取描述符（与 dbx 同一份事实来源），
/// 找不到时使用内置的同构描述符，保证独立运行可用。
/// </summary>
public sealed class ConnectionTypeRegistry
{
    readonly Dictionary<string, ConnectionTypeDescriptor> _byType = new(StringComparer.OrdinalIgnoreCase);
    readonly List<ConnectionTypeDescriptor> _ordered = new();

    public IReadOnlyList<ConnectionTypeDescriptor> All => _ordered;

    public static ConnectionTypeRegistry Load(string? pluginsRoot = null)
    {
        var reg = new ConnectionTypeRegistry();
        if (pluginsRoot is null) pluginsRoot = FindPluginsRoot();
        bool loadedAny = false;
        if (pluginsRoot is not null)
        {
            string dir = Path.Combine(pluginsRoot, "connection-types");
            if (Directory.Exists(dir))
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.yaml").OrderBy(f => f, StringComparer.Ordinal))
                {
                    try
                    {
                        var map = YamlLite.Parse(File.ReadAllText(file));
                        if (!map.ContainsKey("dbType")) continue;
                        reg.Add(ParseDescriptor(map));
                        loadedAny = true;
                    }
                    catch
                    {
                        // 单个描述符损坏不影响其他类型
                    }
                }
            }
        }
        if (!loadedAny)
        {
            foreach (ConnectionTypeDescriptor d in BuiltinDescriptors()) reg.Add(d);
        }
        return reg;
    }

    void Add(ConnectionTypeDescriptor d)
    {
        if (_byType.TryGetValue(d.DbType, out _)) return;
        _byType[d.DbType] = d;
        _ordered.Add(d);
    }

    public ConnectionTypeDescriptor? Find(string dbType) =>
        _byType.TryGetValue(dbType ?? "", out ConnectionTypeDescriptor? d) ? d : null;

    public ConnectionTypeDescriptor Get(string dbType) => Find(dbType) ?? BuiltinFallback(dbType);

    public IReadOnlyList<ConnectionTypeDescriptor> ByCategory(string category) =>
        _ordered.Where(d => string.Equals(d.Category ?? "", category, StringComparison.OrdinalIgnoreCase)).ToList();

    static string? FindPluginsRoot()
    {
        // 1) 环境变量 2) 从程序集所在目录 / 当前目录向上查找 ref/dbx-main/plugins（构建与开发环境）
        string? env = Environment.GetEnvironmentVariable("DBX_PLUGINS_DIR");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env;
        string?[] starts = [AppContext.BaseDirectory, Directory.GetCurrentDirectory(), AppContext.BaseDirectory];
        foreach (string? start in starts)
        {
            if (string.IsNullOrEmpty(start)) continue;
            var dir = new DirectoryInfo(start);
            for (int i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "ref", "dbx-main", "plugins");
                if (Directory.Exists(Path.Combine(candidate, "connection-types"))) return candidate;
                string candidate2 = Path.Combine(dir.FullName, "plugins");
                if (Directory.Exists(Path.Combine(candidate2, "connection-types"))) return candidate2;
            }
        }
        return null;
    }

    static ConnectionTypeDescriptor ParseDescriptor(Dictionary<string, object?> map)
    {
        var traits = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (map.TryGetValue("traits", out object? t) && t is Dictionary<string, object?> tm)
        {
            foreach (var kv in tm)
                if (kv.Value is bool b) traits[kv.Key] = b;
        }
        var caps = new DriverCapabilities();
        if (map.TryGetValue("capabilities", out object? c) && c is Dictionary<string, object?> cm)
        {
            bool Cap(string k) => cm.TryGetValue(k, out object? v) && v is true;
            string typeKey = (YamlLite.Str(map, "dbType") ?? "other").ToLowerInvariant();
            bool FileDb = YamlLite.Bool(map, "localFile");
            bool SqlLike = Cap("sqlExplain") || Cap("sqlFileExecution") || Cap("diagram") || YamlLite.Str(map, "dialect") is { Length: > 0 };
            bool KeyValue = Cap("kv") || typeKey is "redis" or "etcd" or "consul" or "zookeeper" or "valkey" or "memcached" or "nacos";
            bool Document = typeKey is "mongodb" or "couchdb" or "elasticsearch" or "easysearch" or "meilisearch" or "manticoresearch" or "solr" or "dynamodb" or "neo4j" or "nebula" or "milvus" or "qdrant" or "weaviate" or "chromadb" or "mq" or "mqtt" or "kafka";
            caps = new DriverCapabilities
            {
                QueryExecution = Cap("queryExecution"),
                MetadataBrowse = Cap("metadataBrowse"),
                ObjectBrowser = Cap("objectBrowser"),
                TableDataEdit = Cap("tableDataEdit"),
                SqlExplain = Cap("sqlExplain"),
                SqlFormat = SqlLike,
                DatabaseExport = Cap("dataTransfer"),
                TableImport = Cap("tableImport") || Cap("dataTransfer"),
                BackupRestore = false,
                Schemas = Cap("schemaSearch") || Cap("objectBrowser"),
                MultipleStatements = Cap("sqlFileExecution"),
                Transactions = SqlLike && !KeyValue && !Document && !FileDb,
                Pagination = Cap("objectBrowser") || Cap("tableDataEdit"),
                Ssl = !YamlLite.Bool(map, "skipTcpProbe") && !FileDb,
                SshTunnel = !YamlLite.Bool(map, "skipTcpProbe") || FileDb,
                UserManagement = Cap("userAdmin"),
                ProcessList = false,
                KeyValue = KeyValue,
                Document = Document,
                FileDatabase = FileDb,
            };
        }
        string dbType = YamlLite.Str(map, "dbType") ?? "other";
        return new ConnectionTypeDescriptor
        {
            DbType = dbType,
            Order = (int)YamlLite.Long(map, "order", 100),
            Label = YamlLite.Str(map, "label") ?? dbType,
            Dialect = YamlLite.Str(map, "dialect"),
            RuntimeMode = YamlLite.Str(map, "runtimeMode") ?? "native",
            McpMode = YamlLite.Str(map, "mcpMode") ?? "direct",
            DefaultPort = (int)YamlLite.Long(map, "defaultPort", 0),
            LocalFile = YamlLite.Bool(map, "localFile"),
            SingleConnectionPool = YamlLite.Bool(map, "singleConnectionPool"),
            MetadataConnectionScoped = YamlLite.Bool(map, "metadataConnectionScoped", true),
            SkipTcpProbe = YamlLite.Bool(map, "skipTcpProbe"),
            SpecializedSurface = YamlLite.Bool(map, "specializedSurface"),
            FormKind = YamlLite.Str(map, "formKind"),
            Traits = traits,
            Capabilities = caps,
            DefaultDatabase = YamlLite.Str(map, "defaultDatabase"),
            DefaultUsername = YamlLite.Str(map, "defaultUsername"),
            Category = dbType is "mysql" or "postgres" or "sqlite" or "sqlserver" or "oracle" or "clickhouse" or "duckdb" or "mariadb"
                ? "relational"
                : dbType is "redis" or "mongodb" or "elasticsearch" or "etcd" or "meilisearch"
                    ? "nosql"
                    : "other",
        };
    }

    static ConnectionTypeDescriptor BuiltinFallback(string dbType) => new()
    {
        DbType = dbType,
        Label = dbType,
        Order = 999,
        RuntimeMode = "native",
        DefaultPort = 0,
        Capabilities = new DriverCapabilities(),
    };

    static IEnumerable<ConnectionTypeDescriptor> BuiltinDescriptors()
    {
        yield return new ConnectionTypeDescriptor
        {
            DbType = "mysql", Order = 10, Label = "MySQL", Dialect = "MySQL", DefaultPort = 3306, DefaultDatabase = "", DefaultUsername = "root",
            MetadataConnectionScoped = true, Category = "relational",
            Traits = new() { ["diagramSql"] = true, ["showSystemDatabases"] = true },
            Capabilities = new DriverCapabilities { SqlExplain = true, UserManagement = true, ProcessList = true },
        };
        yield return new ConnectionTypeDescriptor
        {
            DbType = "postgres", Order = 20, Label = "PostgreSQL", Dialect = "PostgreSQL", DefaultPort = 5432, DefaultDatabase = "postgres",
            DefaultUsername = "postgres", MetadataConnectionScoped = true, Category = "relational",
            Traits = new() { ["diagramSql"] = true },
            Capabilities = new DriverCapabilities { SqlExplain = true, UserManagement = true, ProcessList = true, Transactions = true },
        };
        yield return new ConnectionTypeDescriptor
        {
            DbType = "sqlite", Order = 30, Label = "SQLite", Dialect = "SQLite", RuntimeMode = "file", LocalFile = true,
            SingleConnectionPool = true, MetadataConnectionScoped = false, SkipTcpProbe = true, Category = "relational",
            Traits = new() { ["diagramSql"] = true },
            Capabilities = new DriverCapabilities { FileDatabase = true, SqlExplain = false, UserManagement = false, Ssl = false },
        };
        yield return new ConnectionTypeDescriptor
        {
            DbType = "redis", Order = 40, Label = "Redis", Dialect = "Redis", DefaultPort = 6379, DefaultDatabase = "0",
            MetadataConnectionScoped = true, Category = "nosql",
            Capabilities = new DriverCapabilities { KeyValue = true, Schemas = false, SqlFormat = false, Transactions = false },
        };
        yield return new ConnectionTypeDescriptor
        {
            DbType = "mongodb", Order = 50, Label = "MongoDB", Dialect = "MongoDB", DefaultPort = 27017, DefaultDatabase = "admin",
            MetadataConnectionScoped = true, Category = "nosql",
            Capabilities = new DriverCapabilities { Document = true, SqlFormat = false, Transactions = true },
        };
        yield return new ConnectionTypeDescriptor
        {
            DbType = "sqlserver", Order = 60, Label = "SQL Server", Dialect = "SQLServer", DefaultPort = 1433, DefaultDatabase = "master",
            DefaultUsername = "sa", MetadataConnectionScoped = true, Category = "relational",
            Capabilities = new DriverCapabilities { SqlExplain = true, UserManagement = true, ProcessList = true },
        };
    }
}
