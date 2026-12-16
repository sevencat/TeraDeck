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
        Assert.Contains(tables, t => t.Name == "users" && t.Type == "BASE TABLE");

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

    // ───────────── 与 dbx 对齐的内部辅助函数测试 ─────────────

    [Theory]
    [InlineData(@"\\?\C:\Users\app\dbx.db", false)]
    [InlineData("//?/C:/Users/app/dbx.db", false)]
    [InlineData(@"\\?\UNC\server\share\dbx.db", true)]
    [InlineData("//?/UNC/server/share/dbx.db", true)]
    [InlineData(@"\\server\share\dbx.db", true)]
    public void Network_path_detection_matches_dbx(string path, bool expected)
    {
        Assert.Equal(expected, SqlitePaths.IsNetworkPath(path));
    }

    [Theory]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\app\data.db", @"file:\\wsl.localhost\Ubuntu\home\app\data.db?nolock=1")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\app\data.db?cache=shared", @"file:\\wsl.localhost\Ubuntu\home\app\data.db?cache=shared&nolock=1")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\app\data.db?nolock=1&cache=shared", @"file:\\wsl.localhost\Ubuntu\home\app\data.db?nolock=1&cache=shared")]
    [InlineData(@"\\?\UNC\server\share\dbx.db", @"file:\\server\share\dbx.db?nolock=1")]
    [InlineData("//?/UNC/server/share/dbx.db", @"file:\\server\share\dbx.db?nolock=1")]
    [InlineData(@"\\?\unc\Server\Share\dbx.db", @"file:\\Server\Share\dbx.db?nolock=1")]
    [InlineData(@"\\?\UNC\server\share\dbx.db?mode=ro", @"file:\\server\share\dbx.db?mode=ro&nolock=1")]
    public void Network_path_uri_appends_nolock_and_restores_verbatim_unc(string path, string expected)
    {
        Assert.Equal(expected, SqlitePaths.NetworkPathUri(path));
    }

    [Fact]
    public void Existing_file_validation_rejects_non_sqlite_files()
    {
        string empty = Path.Combine(_dir, "empty.db");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        SqlitePaths.ValidateExistingSqliteFile(empty);

        string png = Path.Combine(_dir, "image.db");
        File.WriteAllBytes(png, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 15, 0, 1]);
        var ex = Assert.Throws<InvalidOperationException>(() => SqlitePaths.ValidateExistingSqliteFile(png));
        Assert.Equal("Selected file is not a valid SQLite database file.", ex.Message);

        string sqlite = Path.Combine(_dir, "valid.db");
        File.WriteAllBytes(sqlite, "SQLite format 3\0"u8.ToArray());
        SqlitePaths.ValidateExistingSqliteFile(sqlite);
        SqlitePaths.ValidateExistingSqliteFile(sqlite + "?mode=ro");

        // 不存在的文件不校验。
        SqlitePaths.ValidateExistingSqliteFile(Path.Combine(_dir, "missing.db"));
    }

    [Fact]
    public void Validate_file_path_messages_match_file_validator()
    {
        Assert.Equal("File path cannot be empty", Assert.Throws<InvalidOperationException>(() => SqlitePaths.ValidateFilePath("", SqlitePaths.IsNetworkPath)).Message);
        Assert.Equal("File path contains null characters", Assert.Throws<InvalidOperationException>(() => SqlitePaths.ValidateFilePath("a\0b", SqlitePaths.IsNetworkPath)).Message);
        string missing = Path.Combine(_dir, "nope.db");
        Assert.Equal($"File does not exist: {missing}", Assert.Throws<InvalidOperationException>(() => SqlitePaths.ValidateFilePath(missing, SqlitePaths.IsNetworkPath)).Message);
        Assert.Equal($"File path is a directory, not a file: {_dir}", Assert.Throws<InvalidOperationException>(() => SqlitePaths.ValidateFilePath(_dir, SqlitePaths.IsNetworkPath)).Message);
        string ok = Path.Combine(_dir, "ok.db");
        File.WriteAllBytes(ok, Array.Empty<byte>());
        SqlitePaths.ValidateFilePath(ok, SqlitePaths.IsNetworkPath);
        // 网络路径不做本地存在性校验。
        SqlitePaths.ValidateFilePath(@"\\server\share\dbx.db", _ => true);
    }

    [Fact]
    public void Extension_specs_parse_from_url_params()
    {
        List<SqliteExtensionSpec> specs = SqliteCompat.ParseExtensionSpecs(
            "cache=shared&sqlite_extension=%2Fopt%2Fregexp.dylib&sqlite_extensions=%2Fopt%2Ftext.dylib%7Csqlite3_text_init%0A%2Fopt%2Fcrypto.dylib");
        Assert.Equal(3, specs.Count);
        Assert.Equal(new SqliteExtensionSpec("/opt/regexp.dylib", null), specs[0]);
        Assert.Equal(new SqliteExtensionSpec("/opt/text.dylib", "sqlite3_text_init"), specs[1]);
        Assert.Equal(new SqliteExtensionSpec("/opt/crypto.dylib", null), specs[2]);

        Assert.Empty(SqliteCompat.ParseExtensionSpecs(null));
        Assert.Empty(SqliteCompat.ParseExtensionSpecs("?sqlite_extension=&sqlite_extensions=%20%0A"));
        List<SqliteExtensionSpec> single = SqliteCompat.ParseExtensionSpecs("?sqlite_extension=a.dll%7C");
        Assert.Equal(new SqliteExtensionSpec("a.dll|", null), Assert.Single(single));
    }

    [Theory]
    [InlineData("SELECT if(1, 'a', 'b')", "SELECT IIF(1, 'a', 'b')")]
    [InlineData("SELECT if(1, if(0, 'x', 'y'), 'b')", "SELECT IIF(1, IIF(0, 'x', 'y'), 'b')")]
    [InlineData("SELECT substring(name, 1, 3) FROM t", "SELECT substr(name, 1, 3) FROM t")]
    [InlineData("SELECT 'if(1,2,3)' AS literal, 'substring(x,1,2)', if(1, 'ok', 'no')", "SELECT 'if(1,2,3)' AS literal, 'substring(x,1,2)', IIF(1, 'ok', 'no')")]
    [InlineData("-- if(1,2,3) is a comment\nSELECT if(1, 'x', 'y')", "-- if(1,2,3) is a comment\nSELECT IIF(1, 'x', 'y')")]
    [InlineData("/* if(1,2,3) */ SELECT if(1, 'x', 'y')", "/* if(1,2,3) */ SELECT IIF(1, 'x', 'y')")]
    [InlineData("SELECT difference(1,2), stiff(1), if_thing(1), 1.if(2), t.if(2)", "SELECT difference(1,2), stiff(1), if_thing(1), 1.if(2), t.if(2)")]
    [InlineData("SELECT if  (1, 'a', 'b')", "SELECT IIF  (1, 'a', 'b')")]
    [InlineData("SELECT IF(1,'a','b')", "SELECT IIF(1,'a','b')")]
    public void Sql_normalization_matches_dbx(string sql, string expected)
    {
        Assert.Equal(expected, SqliteCompat.NormalizeSqliteSql(sql));
    }

    [Theory]
    [InlineData("", "main")]
    [InlineData(":memory:", "main")]
    [InlineData("/tmp/app.sqlite", "main")]
    [InlineData("./app.db", "main")]
    [InlineData("../app.db3", "main")]
    [InlineData("~/app.sqlite3", "main")]
    [InlineData(@"C:\data\app.db", "main")]
    [InlineData("file:/tmp/app.sqlite", "main")]
    [InlineData("sqlite:/tmp/app.sqlite", "main")]
    [InlineData("relative.sqlite?mode=ro", "main")]
    [InlineData("main", "main")]
    [InlineData("analytics", "analytics")]
    public void Sqlite_schema_name_repairs_file_paths_and_preserves_attached_aliases(string value, string expected)
    {
        Assert.Equal(expected, SqliteSession.SqliteSchemaName(value));
    }

    [Theory]
    [InlineData("SELECT 1", true)]
    [InlineData("(SELECT 1)", true)]
    [InlineData("/* c */ SELECT 1", true)]
    [InlineData("-- c\nPRAGMA table_info(t)", true)]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x", true)]
    [InlineData("EXPLAIN QUERY PLAN SELECT 1", true)]
    [InlineData("VALUES (1)", false)]
    [InlineData("INSERT INTO t VALUES (1)", false)]
    [InlineData("CREATE TABLE t (id INTEGER)", false)]
    [InlineData("INSERT INTO t SELECT 'RETURNING' FROM x", false)]
    [InlineData("INSERT INTO t VALUES (1) RETURNING id", true)]
    [InlineData("UPDATE t SET a = 1 WHERE id = 2 RETURNING *", true)]
    [InlineData("DELETE FROM t WHERE id = 1 RETURNING id;", true)]
    [InlineData("INSERT INTO t VALUES (1) RETURNING id; SELECT 2", false)]
    public void Statement_returns_rows_matches_dbx(string sql, bool expected)
    {
        Assert.Equal(expected, SqliteCompat.StatementReturnsRows(sql));
    }

    [Theory]
    [InlineData("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT)", "id")]
    [InlineData("CREATE TABLE t (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT)", "id")]
    [InlineData("CREATE TABLE t (\"OnlineLogId\" INTEGER NOT NULL CONSTRAINT \"PK_OnlineLogs\" PRIMARY KEY AUTOINCREMENT, x TEXT)", "onlinelogid")]
    [InlineData("CREATE TABLE t (id INT PRIMARY KEY, name TEXT)", "")]
    [InlineData("CREATE TABLE t (id BIGINT PRIMARY KEY, name TEXT)", "")]
    [InlineData("CREATE TABLE t (id INTEGER PRIMARY KEY) WITHOUT ROWID", "")]
    [InlineData("CREATE TABLE t (a INTEGER, b INTEGER, PRIMARY KEY (a, b))", "")]
    [InlineData("CREATE TABLE t (id INTEGER, name TEXT, PRIMARY KEY (id))", "id")]
    [InlineData("CREATE TABLE t (id INTEGER PRIMARY KEY, count INTEGER NOT NULL)", "id")]
    [InlineData("CREATE TABLE t (id TEXT, kind TEXT CHECK (kind IN ('PRIMARY KEY','OTHER')))", "")]
    [InlineData("CREATE TABLE t (\r\n  -- PRIMARY KEY\r\n  id INTEGER /* PRIMARY KEY */,\r\n  name TEXT\r\n)", "")]
    [InlineData("CREATE TABLE t (id INTEGER PRIMARY KEY) /* PRIMARY KEY (x) */", "id")]
    [InlineData("", "")]
    [InlineData("CREATE VIEW v AS SELECT 1", "")]
    public void Autoincrement_parser_matches_dbx(string sql, string expected)
    {
        HashSet<string> cols = SqliteAutoincrementParser.Parse(sql);
        Assert.Equal(expected, string.Join(",", cols.OrderBy(c => c, StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("CREATE TRIGGER trg AFTER INSERT ON t BEGIN SELECT 1; END", "AFTER", "INSERT")]
    [InlineData("CREATE TRIGGER trg BEFORE UPDATE OF a, b ON t BEGIN SELECT 1; END", "BEFORE", "UPDATE")]
    [InlineData("CREATE TRIGGER trg INSTEAD OF DELETE ON v BEGIN SELECT 1; END", "INSTEAD OF", "DELETE")]
    [InlineData("-- leading comment\n/* block */ CREATE TRIGGER IF NOT EXISTS main.[trg] AFTER DELETE ON t BEGIN SELECT 1; END", "AFTER", "DELETE")]
    [InlineData("CREATE TRIGGER trg BEFORE INSERT ON t BEGIN UPDATE other SET x = 1; END", "BEFORE", "INSERT")]
    [InlineData("CREATE TRIGGER trg ON_T AFTER INSERT BEGIN SELECT 1; END", "AFTER", "INSERT")]
    public void Trigger_header_parser_extracts_timing_and_event(string sql, string timing, string evt)
    {
        Assert.Equal((timing, evt), SqliteSession.ParseSqliteTriggerHeader(sql));
    }

    [Fact]
    public void Value_conversion_matches_dbx()
    {
        Assert.Equal("aABCD\\z", SqliteCompat.UnistrText(@"a\0041\u0042\+000043\U00000044\\z"));
        Assert.Equal("", SqliteSession.HexLower(ReadOnlySpan<byte>.Empty));
        Assert.Equal("0a7b23", SqliteSession.HexLower(new byte[] { 0x0A, 0x7B, 0x23 }));
        Assert.True(SqliteCompat.IsSqliteTextAffinity("VARCHAR(20)"));
        Assert.True(SqliteCompat.IsSqliteTextAffinity("nvarchar"));
        Assert.False(SqliteCompat.IsSqliteTextAffinity("BLOB"));
        Assert.False(SqliteCompat.IsSqliteTextAffinity(null));

        Assert.Equal("INTEGER", SqliteSession.MapTypeName("BIGINT"));
        Assert.Equal("REAL", SqliteSession.MapTypeName("NUMERIC"));
        Assert.Equal("BLOB", SqliteSession.MapTypeName("BLOB"));
        Assert.Equal("TEXT", SqliteSession.MapTypeName("CLOB"));
        Assert.Equal("CUSTOM", SqliteSession.MapTypeName("CUSTOM"));

        // TEXT 亲和列中的 BLOB 显示为文本；BLOB 列显示为小写 0x 十六进制。
        byte[] json = "{\"title\":\"中文\"}"u8.ToArray();
        Assert.Equal("{\"title\":\"中文\"}", SqliteSession.ConvertValue(json, "TEXT", "TEXT"));
        Assert.Equal("0x" + Convert.ToHexStringLower(json), SqliteSession.ConvertValue(json, "BLOB", "BLOB"));
        Assert.Equal("0x" + Convert.ToHexStringLower(json), SqliteSession.ConvertValue(json, "BLOB", null));
        Assert.Null(SqliteSession.ConvertValue(double.NaN, "REAL", "REAL"));
        Assert.Null(SqliteSession.ConvertValue(double.PositiveInfinity, "REAL", "REAL"));
        Assert.Equal("0.5", SqliteSession.ConvertValue(0.5, "REAL", "REAL"));
        Assert.Equal("42", SqliteSession.ConvertValue(42L, "INTEGER", "INTEGER"));
        Assert.Null(SqliteSession.ConvertValue(null, "TEXT", "TEXT"));

        Assert.Equal((5, null, null), SqliteSession.ParseTypeLength("VARCHAR(5)"));
        Assert.Equal((null, 10, 2), SqliteSession.ParseTypeLength("DECIMAL(10, 2)"));
        Assert.Equal((null, null, null), SqliteSession.ParseTypeLength("INTEGER"));
        Assert.Equal((null, null, null), SqliteSession.ParseTypeLength("VARCHAR(-1)"));
    }

    [Fact]
    public async Task Compat_functions_if_and_unistr_work_through_driver()
    {
        var driver = new SqliteDriver();
        await using IDatabaseSession s = await driver.ConnectAsync(Config, new ConnectionEndpoint { FilePath = _dbPath });

        // if(/substring 归一化后的查询。
        QueryResult r = await s.ExecuteQueryAsync("SELECT if(1 = 1, 'yes', 'no') AS answer, substring('abcdef', 2, 3) AS sub");
        Assert.Equal("yes", r.Rows[0][0]);
        Assert.Equal("bcd", r.Rows[0][1]);

        // 原生 unistr(1) 注册：直接查、空串、数字参数。
        QueryResult u = await s.ExecuteQueryAsync(@"SELECT unistr('a\0041'), unistr(''), unistr(12), unistr(NULL)");
        Assert.Equal("aA", u.Rows[0][0]);
        Assert.Equal("", u.Rows[0][1]);
        Assert.Equal("12", u.Rows[0][2]);
        Assert.Null(u.Rows[0][3]);

        // 视图里存了原始的 if()/unistr()：经数据库连接直接创建，再查询时依赖原生 if 与 unistr。
        await s.ExecuteMultiAsync("CREATE VIEW a AS SELECT if(1, unistr('hello'), 'world') AS a;");
        List<TableInfo> tables = await s.ListTablesAsync(null, null);
        Assert.Contains(tables, t => t.Name == "a" && t.Type == "VIEW");
        QueryResult view = await s.ExecuteQueryAsync("SELECT * FROM a");
        Assert.Equal("hello", view.Rows[0][0]);

        // busy_timeout 被设为 10s（对应 dbx）。
        QueryResult timeout = await s.ExecuteQueryAsync("PRAGMA busy_timeout");
        Assert.Equal("10000", timeout.Rows[0][0]);

        // if() 少于两个参数报错（原生注册路径）。
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => s.ExecuteQueryAsync("SELECT if(1)"));
    }
}
