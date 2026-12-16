using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.Core.Tests;

/// <summary>本机实库联调测试（MariaDB 3307 / Redis 6379），通过环境变量注入凭据，连接不可用时自动跳过。</summary>
public sealed class LiveDriverTests
{
    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    private static ConnectionConfig MysqlConfig() => new()
    {
        Id = "live-mysql",
        Name = "MariaDB",
        DbType = "mysql",
        Host = Env("DBDECK_TEST_MYSQL_HOST", "127.0.0.1"),
        Port = int.TryParse(Env("DBDECK_TEST_MYSQL_PORT", "3307"), out int p) ? p : 3307,
        Username = Env("DBDECK_TEST_MYSQL_USER", "root"),
        Password = Env("DBDECK_TEST_MYSQL_PASSWORD", ""),
        Database = "mysql",
        Ssl = new SslConfig { Mode = SslMode.Disable },
    };

    private static ConnectionConfig RedisConfig() => new()
    {
        Id = "live-redis",
        Name = "Redis",
        DbType = "redis",
        Host = Env("DBDECK_TEST_REDIS_HOST", "127.0.0.1"),
        Port = int.TryParse(Env("DBDECK_TEST_REDIS_PORT", "6379"), out int p) ? p : 6379,
        Password = Env("DBDECK_TEST_REDIS_PASSWORD", ""),
        Database = "0",
    };

    [Fact]
    public async Task Mysql_live_smoke()
    {
        ConnectionConfig cfg = MysqlConfig();
        ConnectionTestResult test = await new MysqlDriver().TestConnectionAsync(cfg);
        if (!test.Success) return; // 环境不可用则跳过

        Assert.Contains("MySQL", test.ServerVersion);
        await using CoreHost host = CoreHost.CreateInMemory();
        ConnectionResponse resp = await host.Connections.ConnectAsync(cfg);
        Assert.True(resp.Success, resp.Message);

        var session = host.Queries.GetSession(cfg.Id);
        QueryResult select = await session.ExecuteQueryAsync("SELECT 1 AS one, 'hi' AS txt, 2.5 AS num, NULL AS n, CAST(1234567890123 AS SIGNED) AS big, NOW() AS ts, CAST('2026-01-02' AS DATE) AS d, CAST('12:34:56' AS TIME) AS t, CAST('abc' AS BINARY) AS b, 1 AS flag, 3.140 AS amount");
        Assert.Single(select.Rows);
        Assert.Equal("1", select.Rows[0][0]);
        Assert.Equal("hi", select.Rows[0][1]);
        Assert.Equal("2.5", select.Rows[0][2]);
        Assert.Null(select.Rows[0][3]);
        Assert.Equal("1234567890123", select.Rows[0][4]);
        Assert.Equal("2026-01-02", select.Rows[0][6]);
        Assert.Equal("12:34:56", select.Rows[0][7]);
        Assert.Equal("3.140", select.Rows[0][10]);

        string db = "dbdeck_live_test";
        await session.ExecuteQueryAsync("DROP DATABASE IF EXISTS `" + db + "`");
        await session.ExecuteQueryAsync("CREATE DATABASE `" + db + "`");
        try
        {
            await session.UseDatabaseAsync(db);
            Assert.Equal(db, session.CurrentDatabase);
            QueryResult ddl = await session.ExecuteQueryAsync("CREATE TABLE users (id INT AUTO_INCREMENT PRIMARY KEY, name VARCHAR(50) NOT NULL, email VARCHAR(100) UNIQUE, score DECIMAL(10,2) DEFAULT 0, note TEXT, created_at DATETIME DEFAULT CURRENT_TIMESTAMP) ENGINE=InnoDB");
            Assert.Equal(0, ddl.AffectedRows);

            QueryResult ins = await session.ExecuteQueryAsync("INSERT INTO users (name, email, score, note) VALUES ('张丽', 'a@x.com', 9.5, 'hi'), ('李四', 'b@x.com', 12.00, NULL)");
            Assert.Equal(2, ins.AffectedRows);

            QueryResult upd = await session.ExecuteQueryAsync("UPDATE users SET score = 10.5 WHERE name = '张丽'");
            Assert.Equal(1, upd.AffectedRows);

            QueryResult q = await session.ExecuteQueryAsync("SELECT id, name, email, score, note, created_at FROM users ORDER BY id");
            Assert.Equal(2, q.Rows.Count);
            Assert.Equal("1", q.Rows[0][0]);
            Assert.Equal("张丽", q.Rows[0][1]);
            Assert.Equal("10.50", q.Rows[0][3]);
            Assert.Null(q.Rows[1][4]);

            // multi + 逐条错误
            List<SqlStatementResult> multi = await session.ExecuteMultiAsync("SELECT 1; SELECT * FROM not_exists_table; SELECT 2");
            Assert.Equal(3, multi.Count);
            Assert.True(multi[0].Success);
            Assert.False(multi[1].Success);
            Assert.Contains("not_exists_table", multi[1].Error);
            Assert.True(multi[2].Success);

            List<DatabaseInfo> dbs = await session.ListDatabasesAsync();
            DatabaseInfo mine = Assert.Single(dbs, d => d.Name == db);
            Assert.False(mine.IsSystem);
            Assert.True(Assert.Single(dbs, d => d.Name == "mysql").IsSystem);

            List<TableInfo> tables = await session.ListTablesAsync(db, null);
            TableInfo users = Assert.Single(tables, t => t.Name == "users");
            Assert.Equal("table", users.Type);
            Assert.Equal("InnoDB", users.Engine);

            TableSchemaInfo schema = await session.GetTableSchemaAsync(db, null, "users");
            Assert.Equal(6, schema.Columns.Count);
            ColumnInfo idCol = schema.Columns[0];
            Assert.True(idCol.IsPrimaryKey);
            Assert.True(idCol.IsAutoIncrement);
            Assert.Equal("INT", idCol.Type);
            Assert.True(schema.Columns[2].IsUnique);
            Assert.Contains(schema.Indexes, i => i.IsPrimary && i.Columns.SequenceEqual(new[] { "id" }));
            Assert.Contains("CREATE TABLE", schema.CreateSql);

            // 偏移 1 之后只剩 1 行：limit 1 刚好取完，不算截断。
            QueryResult data = await session.GetTableDataAsync(db, null, "users", 1, 1, "id", null);
            Assert.Single(data.Rows);
            Assert.Equal("李四", data.Rows[0][1]);
            Assert.False(data.Truncated);
            QueryResult dataPage = await session.GetTableDataAsync(db, null, "users", 5, 0, "id", null);
            Assert.Equal(2, dataPage.Rows.Count);
            Assert.False(dataPage.Truncated);
            // 直接验证驱动侧 MaxRows 截断：读取 1 行但表里有 2 行时为截断。
            QueryResult capped = await session.ExecuteQueryAsync("SELECT id, name FROM users ORDER BY id", new QueryExecutionOptions { MaxRows = 1 });
            Assert.Single(capped.Rows);
            Assert.True(capped.Truncated);

            long count = await session.CountTableRowsAsync(db, null, "users", "id >= 1");
            Assert.Equal(2, count);

            QueryResult plan = await session.ExplainAsync("SELECT * FROM users WHERE id = 1");
            Assert.True(plan.Rows.Count > 0);

            // 视图源码
            await session.ExecuteQueryAsync("CREATE VIEW v_users AS SELECT id, name FROM users");
            string? viewSql = await session.GetObjectSourceAsync(db, null, "v_users", "view");
            Assert.Contains("SELECT", viewSql, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await session.ExecuteQueryAsync("DROP DATABASE IF EXISTS `" + db + "`");
        }
    }

    [Fact]
    public async Task Redis_live_smoke()
    {
        ConnectionConfig cfg = RedisConfig();
        ConnectionTestResult test = await new RedisDriver().TestConnectionAsync(cfg);
        if (!test.Success)
        {
            // 服务端可能开启 requirepass：未提供密码时视为环境不可用而跳过；已提供密码仍失败属于真实故障。
            bool needsAuth = string.IsNullOrEmpty(cfg.Password)
                && (test.Message.Contains("认证", StringComparison.OrdinalIgnoreCase)
                    || test.Message.Contains("NOAUTH", StringComparison.OrdinalIgnoreCase));
            if (needsAuth) return;
            Assert.Fail(test.Message);
        }

        await using CoreHost host = CoreHost.CreateInMemory();
        ConnectionResponse resp = await host.Connections.ConnectAsync(cfg with { Database = "9" });
        Assert.True(resp.Success, resp.Message);
        var session = host.Queries.GetSession(cfg.Id);
        Assert.StartsWith("Redis", session.ServerVersion);
        Assert.Equal("db9", session.CurrentDatabase);
        try
        {
            QueryResult set = await session.ExecuteQueryAsync("SET dbdeck:str \"hello world\"");
            Assert.Equal(1, set.AffectedRows);
            QueryResult get = await session.ExecuteQueryAsync("GET dbdeck:str");
            Assert.Equal("hello world", Assert.Single(get.Rows)[0]);

            await session.ExecuteQueryAsync("DEL dbdeck:hash dbdeck:list dbdeck:set dbdeck:zset");
            await session.ExecuteQueryAsync("HSET dbdeck:hash f1 v1 f2 v2");
            await session.ExecuteQueryAsync("RPUSH dbdeck:list a b c");
            await session.ExecuteQueryAsync("SADD dbdeck:set x y");
            await session.ExecuteQueryAsync("ZADD dbdeck:zset 1 m1 2 m2");

            QueryResult h = await session.ExecuteQueryAsync("HGETALL dbdeck:hash");
            Assert.Equal(["f1", "v1"], h.Rows[0]);
            Assert.Equal(2, h.Rows.Count);

            List<TableInfo> keys = await session.ListTablesAsync(null, null);
            Assert.Contains(keys, k => k.Name == "dbdeck:hash" && k.Type == "hash");
            Assert.Contains(keys, k => k.Name == "dbdeck:zset" && k.Type == "zset");

            QueryResult hashData = await session.GetTableDataAsync(null, null, "dbdeck:hash", 100, 0, null, null);
            Assert.Equal(2, hashData.Rows.Count);
            QueryResult listData = await session.GetTableDataAsync(null, null, "dbdeck:list", 2, 1, null, null);
            Assert.Equal("1", listData.Rows[0][0]);
            Assert.Equal("b", listData.Rows[0][1]);
            Assert.False(listData.Truncated); // 3 个元素，offset 1 + limit 2 刚好取完
            QueryResult zsetData = await session.GetTableDataAsync(null, null, "dbdeck:zset", 100, 0, null, null);
            Assert.Equal(["m2", "2"], zsetData.Rows[1]);

            Assert.Equal(3, await session.CountTableRowsAsync(null, null, "dbdeck:list", null));

            List<TreeItem> children = await session.ListTableObjectsAsync(null, null, "dbdeck:hash");
            Assert.Equal(2, children.Count);
            Assert.Contains(children, c => c.Label == "f1");

            await session.ExecuteQueryAsync("FLUSHDB");
            Assert.Equal(0, await session.CountTableRowsAsync(null, null, "dbdeck:str", null));

            // 错误命令
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.ExecuteQueryAsync("NOSUCHCMD a b"));

            // 认证失败
            ConnectionTestResult bad = await new RedisDriver().TestConnectionAsync(cfg with { Password = "definitely-wrong-password" });
            if (!string.IsNullOrEmpty(cfg.Password))
            {
                Assert.False(bad.Success);
                Assert.Contains("认证", bad.Message);
            }
        }
        finally
        {
            try { await session.ExecuteQueryAsync("FLUSHDB"); } catch { }
        }
    }
}
