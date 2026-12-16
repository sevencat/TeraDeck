using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using DbDeck.Core.Persistence;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.Core.Tests;

public sealed class ServiceTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdeck-svc-test-" + Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(_dir, true); } catch { }
        return Task.CompletedTask;
    }

    private string DbPath => Path.Combine(_dir, "svc.db");

    [Fact]
    public async Task Connect_query_history_and_metadata_via_services()
    {
        var paths = new AppPaths(_dir);
        using var state = new StateStore(paths, new SecretCodec(new byte[32]));
        await using CoreHost host = CoreHost.CreateInMemory(state, paths);

        ConnectionConfig cfg = host.Connections.SaveConfig(new ConnectionConfig { Id = "c1", Name = "本地", DbType = "sqlite", Database = DbPath, Password = "p@ss", SavePassword = true });
        Assert.Equal("c1", cfg.Id);
        Assert.Single(host.Connections.ListConfigs());
        Assert.Equal("p@ss", host.Connections.GetConfig("c1")!.Password);

        ConnectionTestResult test = await host.Connections.TestAsync(cfg);
        Assert.True(test.Success, test.Message);
        Assert.Contains("3.", test.ServerVersion);

        ConnectionResponse conn = await host.Connections.ConnectAsync(cfg);
        Assert.True(conn.Success, conn.Message);
        Assert.True(host.Connections.IsConnected("c1"));

        await host.Queries.ExecuteAsync("c1", "create table items (id integer primary key, name text)");
        QueryResult ins = await host.Queries.ExecuteAsync("c1", "insert into items (name) values ('x'), ('y')");
        Assert.Equal(2, ins.AffectedRows);

        List<SqlStatementResult> multi = await host.Queries.ExecuteMultiAsync("c1", "select count(*) from items; select name from items order by id;");
        Assert.Equal(2, multi.Count);
        Assert.Equal("2", multi[0].Result!.Rows[0][0]);

        List<TableInfo> tables = await host.Queries.ListTablesAsync("c1", null, null);
        Assert.Contains(tables, t => t.Name == "items");

        QueryResult data = await host.Queries.GetTableDataAsync("c1", null, null, "items", 10, 0, "id desc", null);
        Assert.Equal("y", data.Rows[0][1]);

        List<QueryHistoryItem> history = host.History.List("c1");
        Assert.True(history.Count >= 3);
        Assert.Contains(history, h => h.Sql.Contains("insert into items") && h.Status == "success" && h.RowCount == 2);

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => host.Queries.ExecuteAsync("c1", "select * from no_such_table"));
        Assert.Contains(host.History.List("c1"), h => h.Status == "error" && h.ErrorMessage != null);

        await host.Connections.DisconnectAsync("c1");
        Assert.False(host.Connections.IsConnected("c1"));
    }

    [Fact]
    public async Task Settings_and_saved_sql_services_roundtrip()
    {
        using var state = new StateStore(new AppPaths(_dir), new SecretCodec(new byte[32]));
        await using CoreHost host = CoreHost.CreateInMemory(state, new AppPaths(_dir));

        host.Settings.Update(s => s with { Theme = "dark", FontSize = 15 });
        Assert.Equal("dark", new SettingsService(state).Current.Theme);
        Assert.Equal(15, new SettingsService(state).Current.FontSize);

        SavedSqlItem item = host.SavedSql.Save(new SavedSqlItem { Name = "全部用户", Sql = "select * from users", Folder = "常用" });
        Assert.NotEmpty(item.Id);
        SavedSqlItem updated = host.SavedSql.Save(item with { Sql = "select id from users" });
        Assert.Equal(item.Id, updated.Id);
        List<SavedSqlItem> list = host.SavedSql.List();
        Assert.Single(list);
        Assert.Equal("select id from users", list[0].Sql);
        host.SavedSql.Delete(item.Id);
        Assert.Empty(host.SavedSql.List());
    }

    [Fact]
    public async Task Unsupported_type_returns_failure_response()
    {
        using var state = StateStore.OpenInMemory();
        await using CoreHost host = CoreHost.CreateInMemory(state, new AppPaths(_dir));
        ConnectionResponse resp = await host.Connections.ConnectAsync(new ConnectionConfig { Id = "x", DbType = "mysql", Database = "d" });
        Assert.False(resp.Success);
        Assert.Contains("mysql", resp.Message);
        ConnectionTestResult test = await host.Connections.TestAsync(new ConnectionConfig { Id = "x", DbType = "mysql" });
        Assert.False(test.Success);
    }

    [Fact]
    public void DriverRegistry_rejects_duplicates_and_finds_profiles()
    {
        var reg = new DriverRegistry();
        reg.Register(new SqliteDriver());
        Assert.Throws<InvalidOperationException>(() => reg.Register(new SqliteDriver()));
        Assert.Same(reg.Find("sqlite"), reg.FindByDriverProfile("sqlite", "sqlite-worker"));
        Assert.Null(reg.Find("postgres"));
    }
}
