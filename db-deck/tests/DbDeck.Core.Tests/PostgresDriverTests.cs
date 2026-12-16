using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using DbDeck.Core.Services;
using Npgsql;
using NpgsqlConnectionStringBuilder = Npgsql.NpgsqlConnectionStringBuilder;
using PostgresSslMode = Npgsql.SslMode;
using Xunit;

namespace DbDeck.Core.Tests;

public sealed class PostgresDriverTests
{
    [Fact]
    public async Task Connect_to_closed_port_fails_with_message()
    {
        var driver = new PostgresDriver();
        ConnectionTestResult r = await driver.TestConnectionAsync(new ConnectionConfig
        {
            Id = "p",
            DbType = "postgres",
            Host = "127.0.0.1",
            Port = 1,
            Username = "postgres",
            Database = "postgres",
            ConnectTimeoutSecs = 1,
            Ssl = new SslConfig { Mode = DbDeck.Core.Models.SslMode.Disable },
        });
        Assert.False(r.Success);
        Assert.False(string.IsNullOrWhiteSpace(r.Message));
    }

    [Fact]
    public void BuildEndpoint_uses_default_port_and_host()
    {
        ConnectionEndpoint ep = PostgresDriver.BuildEndpoint(new ConnectionConfig { Id = "p", DbType = "postgres", Host = "" });
        Assert.Equal("127.0.0.1", ep.Host);
        Assert.Equal(5432, ep.Port);
        Assert.Equal(5433, PostgresDriver.BuildEndpoint(new ConnectionConfig { Id = "p", DbType = "postgres", Host = "pg.local", Port = 5433 }).Port);
    }

    [Fact]
    public void BuildConnectionString_maps_ssl_options_and_defaults()
    {
        NpgsqlConnectionStringBuilder csb = PostgresDriver.BuildConnectionString(new ConnectionConfig
        {
            Id = "p",
            DbType = "postgres",
            Host = "pg.local",
            Port = 5433,
            Username = "u",
            Password = "pw",
            Database = "",
            DefaultSchema = "app",
            ConnectTimeoutSecs = 7,
            Ssl = new SslConfig { Mode = DbDeck.Core.Models.SslMode.Require },
        }, new ConnectionEndpoint { Host = "pg.local", Port = 5433 });
        Assert.Equal("pg.local", csb.Host);
        Assert.Equal(5433, csb.Port);
        Assert.Equal("postgres", csb.Database);
        Assert.Equal("app", csb.SearchPath);
        Assert.Equal(7, csb.Timeout);
        Assert.Equal(Npgsql.SslMode.Require, csb.SslMode);
        Assert.False(csb.Pooling);

        NpgsqlConnectionStringBuilder verify = PostgresDriver.BuildConnectionString(new ConnectionConfig
        {
            Id = "p2",
            DbType = "postgres",
            Ssl = new SslConfig { Mode = DbDeck.Core.Models.SslMode.VerifyIdentity },
        }, new ConnectionEndpoint { Host = "", Port = 0 });
        Assert.Equal(Npgsql.SslMode.VerifyFull, verify.SslMode);
        Assert.Equal("127.0.0.1", verify.Host);
        Assert.Equal(5432, verify.Port);

        NpgsqlConnectionStringBuilder url = PostgresDriver.BuildConnectionString(new ConnectionConfig
        {
            Id = "p3",
            DbType = "postgres",
            UrlParams = "sslmode=verify-full&application_name=app1&connect_timeout=11&options=-c%20TimeZone=UTC",
            Ssl = new SslConfig { Mode = DbDeck.Core.Models.SslMode.Disable },
        }, new ConnectionEndpoint { Host = "pg.local", Port = 5432 });
        Assert.Equal(Npgsql.SslMode.VerifyFull, url.SslMode);
        Assert.Equal("app1", url.ApplicationName);
        Assert.Equal(11, url.Timeout);
        Assert.Equal("-c TimeZone=UTC", url.Options);
    }

    [Fact]
    public void QuoteIdent_escapes_double_quotes()
    {
        Assert.Equal("\"users\"", PostgresSession.QuoteIdentForTest("users"));
        Assert.Equal("\"a\"\"b\"", PostgresSession.QuoteIdentForTest("a\"b"));
        Assert.Equal("users", PostgresSession.QuoteIdentForTest("users").Trim('"'));
    }

    [Fact]
    public void MapTypeName_mirrors_dbx_classify_pg_type()
    {
        Assert.Equal("BLOB", PostgresSession.MapNativeTypeForTest("bytea"));
        Assert.Equal("JSON", PostgresSession.MapNativeTypeForTest("json"));
        Assert.Equal("JSON", PostgresSession.MapNativeTypeForTest("jsonb"));
        Assert.Equal("BOOLEAN", PostgresSession.MapNativeTypeForTest("bool"));
        Assert.Equal("POINT", PostgresSession.MapNativeTypeForTest("point"));
        Assert.Equal("INTERVAL", PostgresSession.MapNativeTypeForTest("interval"));
        Assert.Equal("DATERANGE", PostgresSession.MapNativeTypeForTest("daterange"));
        Assert.Equal("DATE", PostgresSession.MapNativeTypeForTest("date"));
        Assert.Equal("TIME", PostgresSession.MapNativeTypeForTest("time"));
        Assert.Equal("TIME", PostgresSession.MapNativeTypeForTest("timetz"));
        Assert.Equal("DATETIME", PostgresSession.MapNativeTypeForTest("timestamp"));
        Assert.Equal("DATETIME", PostgresSession.MapNativeTypeForTest("timestamptz"));
        Assert.Equal("DATETIME", PostgresSession.MapNativeTypeForTest("timestamp without time zone"));
        Assert.Equal("ARRAY", PostgresSession.MapNativeTypeForTest("_timestamp"));
        Assert.Equal("ARRAY", PostgresSession.MapNativeTypeForTest("_date"));
        Assert.Equal("ARRAY", PostgresSession.MapNativeTypeForTest("_int4"));
        Assert.Equal("ARRAY", PostgresSession.MapNativeTypeForTest("text[]"));
        Assert.Equal("VECTOR", PostgresSession.MapNativeTypeForTest("vector(3)"));
        Assert.Equal("MONEY", PostgresSession.MapNativeTypeForTest("money"));
        Assert.Equal("DECIMAL", PostgresSession.MapNativeTypeForTest("numeric"));
        Assert.Equal("DECIMAL", PostgresSession.MapNativeTypeForTest("decimal"));
        Assert.Equal("UUID", PostgresSession.MapNativeTypeForTest("uuid"));
        Assert.Equal("INET", PostgresSession.MapNativeTypeForTest("inet"));
        Assert.Equal("INET", PostgresSession.MapNativeTypeForTest("cidr"));
        Assert.Equal("MACADDR", PostgresSession.MapNativeTypeForTest("macaddr"));
        Assert.Equal("BIT", PostgresSession.MapNativeTypeForTest("varbit"));
        Assert.Equal("TSVECTOR", PostgresSession.MapNativeTypeForTest("tsvector"));
        Assert.Equal("INTEGER", PostgresSession.MapNativeTypeForTest("oid"));
        Assert.Equal("GEOMETRY", PostgresSession.MapNativeTypeForTest("geometry"));
        Assert.Equal("INTEGER", PostgresSession.MapNativeTypeForTest("int4"));
        Assert.Equal("BIGINT", PostgresSession.MapNativeTypeForTest("int8"));
        Assert.Equal("FLOAT", PostgresSession.MapNativeTypeForTest("float4"));
        Assert.Equal("DOUBLE", PostgresSession.MapNativeTypeForTest("float8"));
        Assert.Equal("TEXT", PostgresSession.MapNativeTypeForTest("varchar"));
        Assert.Equal("TEXT", PostgresSession.MapNativeTypeForTest("text"));
    }

    [Fact]
    public void ConvertValue_formats_values()
    {
        Assert.Null(PostgresSession.ConvertValueForTest(null, "TEXT"));
        Assert.Null(PostgresSession.ConvertValueForTest(DBNull.Value, "TEXT"));
        Assert.Equal("42", PostgresSession.ConvertValueForTest(42L, "BIGINT"));
        Assert.Equal("1.5", PostgresSession.ConvertValueForTest(1.5d, "DOUBLE"));
        Assert.Equal("12.30", PostgresSession.ConvertValueForTest(12.30m, "DECIMAL"));
        Assert.Equal("true", PostgresSession.ConvertValueForTest(true, "BOOLEAN"));
        Assert.Equal("false", PostgresSession.ConvertValueForTest(false, "BOOLEAN"));
        Assert.Equal("2026-01-02", PostgresSession.ConvertValueForTest(new DateTime(2026, 1, 2, 3, 4, 5), "DATE"));
        Assert.Equal("2026-01-02 03:04:05", PostgresSession.ConvertValueForTest(new DateTime(2026, 1, 2, 3, 4, 5), "DATETIME"));
        Assert.Equal("0x0a0b", PostgresSession.ConvertValueForTest(new byte[] { 0x0a, 0x0b }, "BLOB"));
        Assert.Equal("00:01:02", PostgresSession.ConvertValueForTest(new TimeSpan(0, 1, 2), "INTERVAL"));
        Assert.Equal("{\"a\":1}", PostgresSession.ConvertValueForTest(System.Text.Json.JsonDocument.Parse("{\"a\":1}"), "JSON"));
        Assert.Equal("1, 2", PostgresSession.ConvertValueForTest(new[] { 1, 2 }, "ARRAY"));
        Assert.Equal("192.168.1.1", PostgresSession.ConvertValueForTest(System.Net.IPAddress.Parse("192.168.1.1"), "INET"));
        Assert.Equal("9900d1a2-0b1c-4c3d-8e9f-001122334455", PostgresSession.ConvertValueForTest(Guid.Parse("9900d1a2-0b1c-4c3d-8e9f-001122334455"), "UUID"));
    }

    [Fact]
    public void IsQuery_recognizes_query_statements_and_comments()
    {
        Assert.True(PostgresSession.IsQueryForTest("SELECT 1"));
        Assert.True(PostgresSession.IsQueryForTest("/* c */ SELECT 1"));
        Assert.True(PostgresSession.IsQueryForTest("-- 注释\nSELECT 1"));
        Assert.True(PostgresSession.IsQueryForTest("WITH x AS (SELECT 1) SELECT * FROM x"));
        Assert.True(PostgresSession.IsQueryForTest("EXPLAIN SELECT 1"));
        Assert.True(PostgresSession.IsQueryForTest("SHOW search_path"));
        Assert.True(PostgresSession.IsQueryForTest("VALUES (1)"));
        Assert.True(PostgresSession.IsQueryForTest("TABLE users"));
        Assert.False(PostgresSession.IsQueryForTest("INSERT INTO t VALUES (1)"));
        Assert.False(PostgresSession.IsQueryForTest("UPDATE t SET a = 1"));
        Assert.False(PostgresSession.IsQueryForTest("CREATE TABLE t (id INT)"));
    }

    [Fact]
    public void ParseTypmod_extracts_length_precision_scale()
    {
        (int? len, int? p, int? s) = PostgresSession.ParseTypmod("character varying", 4 + 50);
        Assert.Equal(50, len);
        Assert.Null(p);
        Assert.Null(s);
        (_, int? prec, int? scale) = PostgresSession.ParseTypmod("numeric", 4 + ((10 << 16) | 2));
        Assert.Equal(10, prec);
        Assert.Equal(2, scale);
        (int? bitLen, _, _) = PostgresSession.ParseTypmod("bit", 8);
        Assert.Equal(4, bitLen);
        Assert.Equal((null, null, null), PostgresSession.ParseTypmod("text", null));
        Assert.Equal((5, null, null), PostgresSession.ParseTypmod("character varying", 9));
    }

    [Fact]
    public void FormatError_uses_sqlstate_for_postgres_exception()
    {
        var pe = new PostgresException("relation \"x\" does not exist", "ERROR", "ERROR", "42P01", detail: null, hint: null, position: 0);
        string msg = PostgresSession.FormatErrorForTest(pe);
        Assert.Contains("relation \"x\" does not exist", msg);
        Assert.Contains("SQLSTATE 42P01", msg);
        Assert.Equal("boom", PostgresSession.FormatErrorForTest(new InvalidOperationException("boom")));
    }

    [Fact]
    public async Task Host_connect_failure_is_reported_through_service_and_driver_registered()
    {
        await using CoreHost host = CoreHost.CreateInMemory();
        IDatabaseDriver? driver = host.Drivers.Find("postgres");
        Assert.NotNull(driver);
        Assert.IsType<PostgresDriver>(driver);
        Assert.Equal("PostgreSQL", driver!.Name);

        ConnectionResponse resp = await host.Connections.ConnectAsync(new ConnectionConfig
        {
            Id = "p1",
            DbType = "postgres",
            Host = "127.0.0.1",
            Port = 1,
            Username = "postgres",
            Database = "postgres",
            ConnectTimeoutSecs = 1,
            Ssl = new SslConfig { Mode = DbDeck.Core.Models.SslMode.Disable },
        });
        Assert.False(resp.Success);
        Assert.False(string.IsNullOrWhiteSpace(resp.Message));
        Assert.False(host.Connections.IsConnected("p1"));
    }
}
