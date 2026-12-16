using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using Xunit;

namespace DbDeck.Core.Tests;

public sealed class SqliteDriverTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdeck-core-test-" + Guid.NewGuid().ToString("N"));
    private string _dbPath => Path.Combine(_dir, "test.db");

    private ConnectionConfig Config => new() { Id = "c1", Name = "test", DbType = "sqlite", Database = _dbPath };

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

    [Fact]
    public async Task Connect_test_and_query_basic()
    {
        var driver = new SqliteDriver();
        ConnectionTestResult test = await driver.TestConnectionAsync(Config);
        Assert.True(test.Success, test.Message);
        Assert.Contains("3.", test.ServerVersion);

        await using IDatabaseSession session = await driver.ConnectAsync(Config, new ConnectionEndpoint { FilePath = _dbPath });
        Assert.True(session.IsConnected);

        QueryResult r = await session.ExecuteQueryAsync("select 1 as one, 'hi' as txt, 2.5 as num, null as n");
        Assert.Equal(["one", "txt", "num", "n"], r.Columns);
        Assert.Single(r.Rows);
        Assert.Equal(["1", "hi", "2.5", null], r.Rows[0]);
        Assert.Equal("INTEGER", r.ColumnTypes[0]);
        Assert.Equal("TEXT", r.ColumnTypes[1]);
        Assert.Equal("REAL", r.ColumnTypes[2]);
    }

    [Fact]
    public async Task Ddl_insert_update_delete_and_schema()
    {
        var driver = new SqliteDriver();
        await using IDatabaseSession s = await driver.ConnectAsync(Config, new ConnectionEndpoint { FilePath = _dbPath });

        QueryResult ddl = await s.ExecuteQueryAsync("create table users (id integer primary key autoincrement, name text not null, email text unique, age int default 18)");
        Assert.Equal(0, ddl.AffectedRows);

        QueryResult ins = await s.ExecuteQueryAsync("insert into users (name, email) values ('a', 'a@x.com'), ('b', 'b@x.com')");
        Assert.Equal(2, ins.AffectedRows);

        QueryResult q = await s.ExecuteQueryAsync("select id, name, email, age from users order by id");
        Assert.Equal(2, q.Rows.Count);
        Assert.Equal("a", q.Rows[0][1]);

        List<TableInfo> tables = await s.ListTablesAsync(null, null);
        Assert.Contains(tables, t => t.Name == "users" && t.Type == "table");

        TableSchemaInfo schema = await s.GetTableSchemaAsync(null, null, "users");
        Assert.Equal(4, schema.Columns.Count);
        Assert.True(schema.Columns.Single(c => c.Name == "id").IsPrimaryKey);
        Assert.False(schema.Columns.Single(c => c.Name == "name").Nullable);
        Assert.Contains(schema.Indexes, i => i.Name.Contains("sqlite_autoindex"));
        Assert.NotNull(schema.CreateSql);

        long n = await s.CountTableRowsAsync(null, null, "users", null);
        Assert.Equal(2, n);

        long updated = await s.UpdateCellAsync(null, null, "users", "name", "a2", new Dictionary<string, string?> { ["id"] = "1" });
        Assert.Equal(1, updated);
        QueryResult q2 = await s.ExecuteQueryAsync("select name from users where id = 1");
        Assert.Equal("a2", q2.Rows[0][0]);

        long inserted = await s.InsertRowAsync(null, null, "users", new Dictionary<string, string?> { ["name"] = "c", ["email"] = "c@x.com" });
        Assert.Equal(1, inserted);

        long deleted = await s.DeleteRowsAsync(null, null, "users", [new Dictionary<string, string?> { ["id"] = "2" }]);
        Assert.Equal(1, deleted);
        Assert.Equal(2, await s.CountTableRowsAsync(null, null, "users", null));

        QueryResult data = await s.GetTableDataAsync(null, null, "users", 10, 0, "id desc", null);
        Assert.Equal("c", data.Rows[0][1]);

        string? source = await s.GetObjectSourceAsync(null, null, "users", "table");
        Assert.Contains("CREATE TABLE", source, StringComparison.OrdinalIgnoreCase);

        QueryResult plan = await s.ExplainAsync("select * from users where id = 1");
        Assert.NotEmpty(plan.Rows);
    }

    [Fact]
    public async Task Multi_statement_execution_reports_each()
    {
        var driver = new SqliteDriver();
        await using IDatabaseSession s = await driver.ConnectAsync(Config, new ConnectionEndpoint { FilePath = _dbPath });
        List<SqlStatementResult> results = await s.ExecuteMultiAsync(
            "create table t (id int); insert into t values (1); insert into t values (2); select count(*) from t; select * from missing_table;");
        Assert.Equal(5, results.Count);
        Assert.All(results.Take(4), r => Assert.True(r.Success, r.Error));
        Assert.Equal("2", results[3].Result!.Rows[0][0]);
        Assert.False(results[4].Success);
        Assert.Contains("missing_table", results[4].Error);
    }

    [Fact]
    public async Task Max_rows_truncates_and_marks()
    {
        var driver = new SqliteDriver();
        await using IDatabaseSession s = await driver.ConnectAsync(Config, new ConnectionEndpoint { FilePath = _dbPath });
        await s.ExecuteMultiAsync("create table nums (n int); " + string.Concat(Enumerable.Range(1, 20).Select(i => $"insert into nums values ({i});")));
        QueryResult r = await s.ExecuteQueryAsync("select n from nums", new QueryExecutionOptions { MaxRows = 5 });
        Assert.Equal(5, r.Rows.Count);
        Assert.True(r.Truncated);
    }

    [Theory]
    [InlineData("select 1; select 2;", 2)]
    [InlineData("select ';'; select 2", 2)]
    [InlineData("-- c;\nselect 1; /* ; */ select 2;", 2)]
    [InlineData("create trigger trg after insert on t begin update a set x=1; end; select 1;", 2)]
    [InlineData("select $$a;b$$; select 'x''y';", 2)]
    public void Script_splitter_handles_quotes_comments_and_triggers(string sql, int expected)
    {
        Assert.Equal(expected, SqlScriptSplitter.Split(sql).Count);
    }
}
