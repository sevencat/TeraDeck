using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.Core.Tests;

public sealed class MysqlDriverTests
{
    [Fact]
    public async Task Connect_to_closed_port_fails_with_message()
    {
        var driver = new MysqlDriver();
        ConnectionTestResult r = await driver.TestConnectionAsync(new ConnectionConfig
        {
            Id = "m",
            DbType = "mysql",
            Host = "127.0.0.1",
            Port = 1,
            Username = "root",
            Database = "test",
            ConnectTimeoutSecs = 1,
            Ssl = new SslConfig { Mode = SslMode.Disable },
        });
        Assert.False(r.Success);
        Assert.False(string.IsNullOrWhiteSpace(r.Message));
    }

    [Fact]
    public void BuildEndpoint_uses_default_port_and_host()
    {
        ConnectionEndpoint ep = MysqlDriver.BuildEndpoint(new ConnectionConfig { Id = "m", DbType = "mysql", Host = "" });
        Assert.Equal("127.0.0.1", ep.Host);
        Assert.Equal(3306, ep.Port);
        Assert.Equal(3307, MysqlDriver.BuildEndpoint(new ConnectionConfig { Id = "m", DbType = "mysql", Host = "db.local", Port = 3307 }).Port);
    }

    [Fact]
    public void QuoteIdent_escapes_backticks()
    {
        Assert.Equal("`users`", MysqlSession.QuoteIdent("users"));
        Assert.Equal("`a``b`", MysqlSession.QuoteIdent("a`b"));
    }

    [Fact]
    public void MapTypeName_maps_common_mysql_types()
    {
        Assert.Equal("BOOLEAN", MysqlSession.MapNativeTypeForTest("TINYINT"));
        Assert.Equal("INTEGER", MysqlSession.MapNativeTypeForTest("INT"));
        Assert.Equal("INTEGER", MysqlSession.MapNativeTypeForTest("INT24"));
        Assert.Equal("INTEGER", MysqlSession.MapNativeTypeForTest("MEDIUMINT"));
        Assert.Equal("BIGINT", MysqlSession.MapNativeTypeForTest("BIGINT"));
        Assert.Equal("DECIMAL", MysqlSession.MapNativeTypeForTest("DECIMAL"));
        Assert.Equal("DOUBLE", MysqlSession.MapNativeTypeForTest("DOUBLE"));
        Assert.Equal("FLOAT", MysqlSession.MapNativeTypeForTest("FLOAT"));
        Assert.Equal("DATE", MysqlSession.MapNativeTypeForTest("DATE"));
        Assert.Equal("DATETIME", MysqlSession.MapNativeTypeForTest("DATETIME"));
        Assert.Equal("DATETIME", MysqlSession.MapNativeTypeForTest("TIMESTAMP"));
        Assert.Equal("TIME", MysqlSession.MapNativeTypeForTest("TIME"));
        Assert.Equal("BLOB", MysqlSession.MapNativeTypeForTest("TINYBLOB"));
        Assert.Equal("BLOB", MysqlSession.MapNativeTypeForTest("LONGBLOB"));
        Assert.Equal("BLOB", MysqlSession.MapNativeTypeForTest("VARBINARY"));
        Assert.Equal("JSON", MysqlSession.MapNativeTypeForTest("JSON"));
        Assert.Equal("ENUM", MysqlSession.MapNativeTypeForTest("ENUM"));
        Assert.Equal("TEXT", MysqlSession.MapNativeTypeForTest("VARCHAR"));
        Assert.Equal("TEXT", MysqlSession.MapNativeTypeForTest("LONGTEXT"));
        Assert.Equal("TEXT", MysqlSession.MapNativeTypeForTest("CHAR"));
    }

    [Fact]
    public void ConvertValue_formats_values()
    {
        Assert.Null(MysqlSession.ConvertValueForTest(null, "TEXT"));
        Assert.Null(MysqlSession.ConvertValueForTest(DBNull.Value, "TEXT"));
        Assert.Equal("42", MysqlSession.ConvertValueForTest(42L, "INTEGER"));
        Assert.Equal("1.5", MysqlSession.ConvertValueForTest(1.5d, "DOUBLE"));
        Assert.Equal("12.30", MysqlSession.ConvertValueForTest(12.30m, "DECIMAL"));
        Assert.Equal("2026-01-02", MysqlSession.ConvertValueForTest(new DateTime(2026, 1, 2, 3, 4, 5), "DATE"));
        Assert.Equal("2026-01-02 03:04:05", MysqlSession.ConvertValueForTest(new DateTime(2026, 1, 2, 3, 4, 5), "DATETIME"));
        Assert.Equal("0x0a0b", MysqlSession.ConvertValueForTest(new byte[] { 0x0a, 0x0b }, "BLOB"));
        Assert.Equal("00:01:02", MysqlSession.ConvertValueForTest(new TimeSpan(0, 1, 2), "TIME"));
    }

    [Fact]
    public void IsQuery_recognizes_query_statements_and_comments()
    {
        Assert.True(MysqlSession.IsQueryForTest("SELECT 1"));
        Assert.True(MysqlSession.IsQueryForTest("  /* c */ SELECT 1"));
        Assert.True(MysqlSession.IsQueryForTest("-- 注释\nSELECT 1"));
        Assert.True(MysqlSession.IsQueryForTest("# 注释\nSHOW TABLES"));
        Assert.True(MysqlSession.IsQueryForTest("WITH x AS (SELECT 1) SELECT * FROM x"));
        Assert.True(MysqlSession.IsQueryForTest("EXPLAIN SELECT 1"));
        Assert.False(MysqlSession.IsQueryForTest("INSERT INTO t VALUES (1)"));
        Assert.False(MysqlSession.IsQueryForTest("UPDATE t SET a = 1"));
        Assert.False(MysqlSession.IsQueryForTest("CREATE TABLE t (id INT)"));
    }

    [Fact]
    public void ParseColumnType_extracts_lengths()
    {
        (int? len, int? p, int? s) = MysqlSession.ParseColumnTypeForTest("VARCHAR(50)", "VARCHAR");
        Assert.Equal(50, len);
        Assert.Null(p);
        Assert.Null(s);
        (_, int? prec, int? scale) = MysqlSession.ParseColumnTypeForTest("DECIMAL(10,2)", "DECIMAL");
        Assert.Equal(10, prec);
        Assert.Equal(2, scale);
    }

    [Fact]
    public async Task Host_connect_failure_is_reported_through_service()
    {
        await using CoreHost host = CoreHost.CreateInMemory();
        ConnectionResponse resp = await host.Connections.ConnectAsync(new ConnectionConfig
        {
            Id = "m1",
            DbType = "mysql",
            Host = "127.0.0.1",
            Port = 1,
            Username = "root",
            Database = "test",
            ConnectTimeoutSecs = 1,
            Ssl = new SslConfig { Mode = SslMode.Disable },
        });
        Assert.False(resp.Success);
        Assert.False(string.IsNullOrWhiteSpace(resp.Message));
        Assert.False(host.Connections.IsConnected("m1"));
    }
}
