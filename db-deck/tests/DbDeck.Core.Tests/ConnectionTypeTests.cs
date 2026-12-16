using DbDeck.Core.ConnectionTypes;
using DbDeck.Core.Models;
using Xunit;

namespace DbDeck.Core.Tests;

public sealed class ConnectionTypeTests
{
    [Fact]
    public void Registry_loads_dbx_yaml_descriptors_when_available()
    {
        ConnectionTypeRegistry reg = ConnectionTypeRegistry.Load();
        Assert.NotEmpty(reg.All);
        // dbx 仓库里有 89 个描述符；独立运行（找不到 ref/dbx-main）时退化为内置 6 个。
        bool usingDbx = reg.All.Count > 10;
        if (usingDbx)
        {
            ConnectionTypeDescriptor mysql = reg.Get("mysql");
            Assert.Equal("MySQL", mysql.Label);
            Assert.Equal(3306, mysql.DefaultPort);
            Assert.Equal("relational", mysql.Category);
            Assert.True(mysql.Capabilities.QueryExecution);

            ConnectionTypeDescriptor sqlite = reg.Get("sqlite");
            Assert.True(sqlite.LocalFile);
            Assert.True(sqlite.SkipTcpProbe);
            Assert.True(sqlite.Capabilities.FileDatabase);

            Assert.NotNull(reg.Find("postgres"));
            Assert.NotEmpty(reg.ByCategory("nosql"));
        }
        else
        {
            Assert.Equal(6, reg.All.Count);
            Assert.Equal(3306, reg.Get("mysql").DefaultPort);
            Assert.True(reg.Get("sqlite").Capabilities.FileDatabase);
            Assert.True(reg.Get("redis").Capabilities.KeyValue);
        }
        ConnectionTypeDescriptor fallback = reg.Get("unknown-db");
        Assert.Equal("unknown-db", fallback.DbType);
        Assert.Equal(999, fallback.Order);
    }

    [Fact]
    public void Registry_parses_synthetic_plugin_directory()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dbdeck-plugin-" + Guid.NewGuid().ToString("N"));
        string types = Path.Combine(dir, "connection-types");
        Directory.CreateDirectory(types);
        try
        {
            File.WriteAllText(Path.Combine(types, "demo.yaml"), """
                order: 5
                dbType: demo
                label: Demo DB
                dialect: Demo
                runtimeMode: native
                defaultPort: 1234
                localFile: false
                singleConnectionPool: true
                metadataConnectionScoped: false
                skipTcpProbe: true
                traits:
                  diagramSql: true
                  exotic: false
                capabilities:
                  queryExecution: true
                  metadataBrowse: true
                  tableDataEdit: true
                  sqlExplain: false
                  transaction: false
                  kv: true
                defaultDatabase: demo
                defaultUsername: admin
                """);
            ConnectionTypeRegistry reg = ConnectionTypeRegistry.Load(dir);
            ConnectionTypeDescriptor d = Assert.Single(reg.All);
            Assert.Equal("demo", d.DbType);
            Assert.Equal("Demo DB", d.Label);
            Assert.Equal(1234, d.DefaultPort);
            Assert.Equal(5, d.Order);
            Assert.True(d.SingleConnectionPool);
            Assert.False(d.MetadataConnectionScoped);
            Assert.True(d.SkipTcpProbe);
            Assert.True(d.Traits["diagramSql"]);
            Assert.False(d.Traits["exotic"]);
            Assert.True(d.Capabilities.KvOr());
            Assert.False(d.Capabilities.SqlExplain);
            Assert.Equal("other", d.Category);
            Assert.Equal("demo", d.DefaultDatabase);
            Assert.Equal("admin", d.DefaultUsername);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

internal static class CapabilityTestExtensions
{
    public static bool KvOr(this Models.DriverCapabilities c) => c.KeyValue;
}
