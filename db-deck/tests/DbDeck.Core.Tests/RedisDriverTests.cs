using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.Core.Tests;

public sealed class RedisDriverTests
{
    [Fact]
    public async Task Connect_to_closed_port_fails_with_message()
    {
        var driver = new RedisDriver();
        ConnectionTestResult r = await driver.TestConnectionAsync(new ConnectionConfig
        {
            Id = "r",
            DbType = "redis",
            Host = "127.0.0.1",
            Port = 1,
            ConnectTimeoutSecs = 1,
        });
        Assert.False(r.Success);
        Assert.False(string.IsNullOrWhiteSpace(r.Message));
    }

    [Fact]
    public async Task Invalid_database_number_fails()
    {
        var driver = new RedisDriver();
        ConnectionTestResult r = await driver.TestConnectionAsync(new ConnectionConfig
        {
            Id = "r",
            DbType = "redis",
            Host = "127.0.0.1",
            Port = 1,
            Database = "not-a-number",
            ConnectTimeoutSecs = 1,
        });
        Assert.False(r.Success);
        Assert.Contains("整数编号", r.Message);
    }

    [Fact]
    public void BuildEndpoint_uses_default_port_and_host()
    {
        ConnectionEndpoint ep = RedisDriver.BuildEndpoint(new ConnectionConfig { Id = "r", DbType = "redis", Host = "" });
        Assert.Equal("127.0.0.1", ep.Host);
        Assert.Equal(6379, ep.Port);
        Assert.Equal(6390, RedisDriver.BuildEndpoint(new ConnectionConfig { Id = "r", DbType = "redis", Host = "db.local", Port = 6390 }).Port);
    }

    [Fact]
    public void Parse_database_index_defaults_to_zero_and_rejects_negative()
    {
        Assert.Equal(0, RedisDriver.ParseDatabaseIndex(""));
        Assert.Equal(0, RedisDriver.ParseDatabaseIndex(null));
        Assert.Equal(0, RedisDriver.ParseDatabaseIndex("  "));
        Assert.Equal(5, RedisDriver.ParseDatabaseIndex("5"));
        Assert.Throws<InvalidOperationException>(() => RedisDriver.ParseDatabaseIndex("-1"));
        Assert.Throws<InvalidOperationException>(() => RedisDriver.ParseDatabaseIndex("db1"));
    }

    [Fact]
    public void SplitCommand_handles_quotes_and_escapes()
    {
        Assert.Equal(["SET", "k", "hello world"], RedisSession.SplitCommand("SET k \"hello world\""));
        Assert.Equal(["SET", "k", "it's"], RedisSession.SplitCommand("  SET   k   'it\\'s' "));
        Assert.Equal(["SET", "k", "a\nb"], RedisSession.SplitCommand("SET k \"a\\nb\""));
        Assert.Equal(["PING"], RedisSession.SplitCommand("PING"));
        Assert.Empty(RedisSession.SplitCommand("   "));
    }

    [Fact]
    public void EncodeCommand_builds_resp_array()
    {
        byte[] bytes = RedisConnection.EncodeCommand(["SET", "k", "值"]);
        string text = System.Text.Encoding.UTF8.GetString(bytes);
        // 值为 UTF-8 编码后的 3 字节。
        Assert.Equal("*3\r\n$3\r\nSET\r\n$1\r\nk\r\n$3\r\n值\r\n", text);
    }

    [Fact]
    public async Task Host_registers_mysql_and_redis_drivers()
    {
        await using CoreHost host = CoreHost.CreateInMemory();
        Assert.NotNull(host.Drivers.Find("sqlite"));
        Assert.NotNull(host.Drivers.Find("mysql"));
        Assert.IsType<MysqlDriver>(host.Drivers.Find("mysql"));
        Assert.IsType<RedisDriver>(host.Drivers.Find("redis"));
        Assert.Equal("mysql", host.Drivers.FindByDriverProfile("mysql", "mariadb")?.DbType);
        Assert.Equal("redis", host.Drivers.FindByDriverProfile("redis", "valkey")?.DbType);
        Assert.IsType<PostgresDriver>(host.Drivers.Find("postgres"));
        Assert.IsType<SqlServerDriver>(host.Drivers.Find("sqlserver"));
    }
}
