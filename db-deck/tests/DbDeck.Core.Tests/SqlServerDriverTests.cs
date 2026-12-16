using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.Core.Tests;

public sealed class SqlServerDriverTests
{
    [Fact]
    public async Task Connect_to_closed_port_fails_with_message()
    {
        var driver = new SqlServerDriver();
        ConnectionTestResult r = await driver.TestConnectionAsync(new ConnectionConfig
        {
            Id = "s",
            DbType = "sqlserver",
            Host = "127.0.0.1",
            Port = 1,
            Username = "sa",
            Database = "master",
            ConnectTimeoutSecs = 1,
            Ssl = new SslConfig { Mode = SslMode.Disable },
        });
        Assert.False(r.Success);
        Assert.False(string.IsNullOrWhiteSpace(r.Message));
    }

    [Fact]
    public void BuildEndpoint_uses_default_port_and_host()
    {
        ConnectionEndpoint ep = SqlServerDriver.BuildEndpoint(new ConnectionConfig { Id = "s", DbType = "sqlserver", Host = "" });
        Assert.Equal("127.0.0.1", ep.Host);
        Assert.Equal(1433, ep.Port);
        Assert.Equal(1434, SqlServerDriver.BuildEndpoint(new ConnectionConfig { Id = "s", DbType = "sqlserver", Host = "ms.local", Port = 1434 }).Port);
    }

    [Fact]
    public void BuildConnectionString_uses_host_port_and_master_default()
    {
        Microsoft.Data.SqlClient.SqlConnectionStringBuilder csb = SqlServerDriver.BuildConnectionString(new ConnectionConfig
        {
            Id = "s",
            DbType = "sqlserver",
            Host = "ms.local",
            Port = 1434,
            Username = "sa",
            Password = "pw",
            Database = "",
            ConnectTimeoutSecs = 9,
            Ssl = new SslConfig { Mode = SslMode.Disable },
        }, new ConnectionEndpoint { Host = "ms.local", Port = 1434 });
        Assert.Equal("ms.local,1434", csb.DataSource);
        Assert.Equal("master", csb.InitialCatalog);
        Assert.Equal(9, csb.ConnectTimeout);
        Assert.False(csb.Pooling);
        Assert.True(csb.TrustServerCertificate);

        Microsoft.Data.SqlClient.SqlConnectionStringBuilder named = SqlServerDriver.BuildConnectionString(new ConnectionConfig
        {
            Id = "s2",
            DbType = "sqlserver",
            Host = @"MYPC\SQLEXPRESS",
            Ssl = new SslConfig { Mode = SslMode.Require },
        }, new ConnectionEndpoint { Host = @"MYPC\SQLEXPRESS", Port = 1433 });
        Assert.Equal(@"MYPC\SQLEXPRESS", named.DataSource);
        Assert.Equal(Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Mandatory, named.Encrypt);
        Assert.False(named.TrustServerCertificate);

        Microsoft.Data.SqlClient.SqlConnectionStringBuilder url = SqlServerDriver.BuildConnectionString(new ConnectionConfig
        {
            Id = "s3",
            DbType = "sqlserver",
            UrlParams = "encrypt=false&trustServerCertificate=false&connect timeout=12",
        }, new ConnectionEndpoint { Host = "ms.local", Port = 1433 });
        Assert.Equal(Microsoft.Data.SqlClient.SqlConnectionEncryptOption.Optional, url.Encrypt);
        Assert.False(url.TrustServerCertificate);
        Assert.Equal(12, url.ConnectTimeout);
    }

    [Fact]
    public void QuoteIdent_escapes_closing_brackets()
    {
        Assert.Equal("[users]", SqlServerSession.QuoteIdentForTest("users"));
        Assert.Equal("[a]]b]", SqlServerSession.QuoteIdentForTest("a]b"));
    }

    [Fact]
    public void MapTypeName_maps_common_sqlserver_types()
    {
        Assert.Equal("BOOLEAN", SqlServerSession.MapNativeTypeForTest("bit"));
        Assert.Equal("INTEGER", SqlServerSession.MapNativeTypeForTest("int"));
        Assert.Equal("INTEGER", SqlServerSession.MapNativeTypeForTest("smallint"));
        Assert.Equal("INTEGER", SqlServerSession.MapNativeTypeForTest("tinyint"));
        Assert.Equal("BIGINT", SqlServerSession.MapNativeTypeForTest("bigint"));
        Assert.Equal("DECIMAL", SqlServerSession.MapNativeTypeForTest("decimal"));
        Assert.Equal("DECIMAL", SqlServerSession.MapNativeTypeForTest("money"));
        Assert.Equal("DECIMAL", SqlServerSession.MapNativeTypeForTest("numeric(10, 2)"));
        Assert.Equal("DOUBLE", SqlServerSession.MapNativeTypeForTest("float"));
        Assert.Equal("DOUBLE", SqlServerSession.MapNativeTypeForTest("real"));
        Assert.Equal("DATE", SqlServerSession.MapNativeTypeForTest("date"));
        Assert.Equal("DATETIME", SqlServerSession.MapNativeTypeForTest("datetime"));
        Assert.Equal("DATETIME", SqlServerSession.MapNativeTypeForTest("datetime2"));
        Assert.Equal("DATETIME", SqlServerSession.MapNativeTypeForTest("datetimeoffset"));
        Assert.Equal("TIME", SqlServerSession.MapNativeTypeForTest("time"));
        Assert.Equal("BLOB", SqlServerSession.MapNativeTypeForTest("varbinary"));
        Assert.Equal("BLOB", SqlServerSession.MapNativeTypeForTest("image"));
        Assert.Equal("UUID", SqlServerSession.MapNativeTypeForTest("uniqueidentifier"));
        Assert.Equal("TEXT", SqlServerSession.MapNativeTypeForTest("nvarchar"));
        Assert.Equal("TEXT", SqlServerSession.MapNativeTypeForTest("varchar"));
        Assert.Equal("TEXT", SqlServerSession.MapNativeTypeForTest("xml"));
    }

    [Fact]
    public void ConvertValue_formats_values()
    {
        Assert.Null(SqlServerSession.ConvertValueForTest(null, "TEXT"));
        Assert.Null(SqlServerSession.ConvertValueForTest(DBNull.Value, "TEXT"));
        Assert.Equal("42", SqlServerSession.ConvertValueForTest(42L, "INTEGER"));
        Assert.Equal("1.5", SqlServerSession.ConvertValueForTest(1.5d, "DOUBLE"));
        Assert.Equal("12.30", SqlServerSession.ConvertValueForTest(12.30m, "DECIMAL"));
        Assert.Equal("1", SqlServerSession.ConvertValueForTest(true, "BOOLEAN"));
        Assert.Equal("2026-01-02", SqlServerSession.ConvertValueForTest(new DateTime(2026, 1, 2, 3, 4, 5), "DATE"));
        Assert.Equal("2026-01-02 03:04:05", SqlServerSession.ConvertValueForTest(new DateTime(2026, 1, 2, 3, 4, 5), "DATETIME"));
        Assert.Equal("0x0a0b", SqlServerSession.ConvertValueForTest(new byte[] { 0x0a, 0x0b }, "BLOB"));
        Assert.Equal("00:01:02", SqlServerSession.ConvertValueForTest(new TimeSpan(0, 1, 2), "TIME"));
        Assert.Equal("9900d1a2-0b1c-4c3d-8e9f-001122334455", SqlServerSession.ConvertValueForTest(Guid.Parse("9900d1a2-0b1c-4c3d-8e9f-001122334455"), "UUID"));
    }

    [Fact]
    public void IsQuery_recognizes_query_statements_and_comments()
    {
        Assert.True(SqlServerSession.IsQueryForTest("SELECT 1"));
        Assert.True(SqlServerSession.IsQueryForTest("/* c */ SELECT 1"));
        Assert.True(SqlServerSession.IsQueryForTest("-- 注释\nSELECT 1"));
        Assert.True(SqlServerSession.IsQueryForTest("WITH x AS (SELECT 1) SELECT * FROM x"));
        Assert.True(SqlServerSession.IsQueryForTest("EXEC sp_who"));
        Assert.True(SqlServerSession.IsQueryForTest("VALUES (1)"));
        Assert.False(SqlServerSession.IsQueryForTest("INSERT INTO t VALUES (1)"));
        Assert.False(SqlServerSession.IsQueryForTest("UPDATE t SET a = 1"));
        Assert.False(SqlServerSession.IsQueryForTest("CREATE TABLE t (id INT)"));
    }

    [Fact]
    public void BuildPagedQuery_uses_offset_fetch_with_order_by_fallback()
    {
        Assert.Equal("SELECT * FROM [dbo].[users] ORDER BY (SELECT NULL) OFFSET 20 ROWS FETCH NEXT 10 ROWS ONLY",
            SqlServerSession.BuildPagedQueryForTest("SELECT * FROM [dbo].[users]", 10, 20));
        Assert.Equal("SELECT * FROM [dbo].[users] ORDER BY [id] DESC OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY",
            SqlServerSession.BuildPagedQueryForTest("SELECT * FROM [dbo].[users] ORDER BY [id] DESC;", 5, 0));
        Assert.Equal("SELECT * FROM (SELECT [id] FROM t ORDER BY [id]) AS x ORDER BY (SELECT NULL) OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY",
            SqlServerSession.BuildPagedQueryForTest("SELECT * FROM (SELECT [id] FROM t ORDER BY [id]) AS x", 5, 0));
        Assert.True(SqlServerSession.HasTopLevelOrderByForTest("SELECT a FROM t WHERE note = 'ORDER BY x' ORDER BY a"));
        Assert.False(SqlServerSession.HasTopLevelOrderByForTest("SELECT a FROM t /* ORDER BY a */ WHERE b = 1"));
    }

    [Fact]
    public void ParseColumn_extracts_lengths()
    {
        (int? len, int? p, int? s) = SqlServerSession.ParseSqlServerColumn("varchar", 50, 0, 0);
        Assert.Equal(50, len);
        Assert.Null(p);
        Assert.Null(s);
        (int? nlen, _, _) = SqlServerSession.ParseSqlServerColumn("nvarchar", 100, 0, 0);
        Assert.Equal(50, nlen);
        (int? maxLen, _, _) = SqlServerSession.ParseSqlServerColumn("nvarchar", -1, 0, 0);
        Assert.Null(maxLen);
        (_, int? prec, int? scale) = SqlServerSession.ParseSqlServerColumn("decimal", 9, 10, 2);
        Assert.Equal(10, prec);
        Assert.Equal(2, scale);
    }

    [Fact]
    public void FormatError_uses_sqlserver_error_message()
    {
        Assert.Equal("boom", SqlServerSession.FormatErrorForTest(new InvalidOperationException("boom")));
    }

    [Fact]
    public async Task Host_connect_failure_is_reported_through_service_and_driver_registered()
    {
        await using CoreHost host = CoreHost.CreateInMemory();
        IDatabaseDriver? driver = host.Drivers.Find("sqlserver");
        Assert.NotNull(driver);
        Assert.IsType<SqlServerDriver>(driver);
        Assert.Equal("SQL Server", driver!.Name);

        ConnectionResponse resp = await host.Connections.ConnectAsync(new ConnectionConfig
        {
            Id = "s1",
            DbType = "sqlserver",
            Host = "127.0.0.1",
            Port = 1,
            Username = "sa",
            Database = "master",
            ConnectTimeoutSecs = 1,
            Ssl = new SslConfig { Mode = SslMode.Disable },
        });
        Assert.False(resp.Success);
        Assert.False(string.IsNullOrWhiteSpace(resp.Message));
        Assert.False(host.Connections.IsConnected("s1"));
    }
}
