using DbDeck.Core.Drivers;
using DbDeck.Core.Models;
using DbDeck.Core.Persistence;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.Core.Tests;

public sealed class QueryCancelRegistryTests
{
    [Fact]
    public void Register_cancel_triggers_token_and_removes_on_dispose()
    {
        var reg = new QueryCancelRegistry();
        QueryRegistration r = reg.Register("ex-1");
        Assert.Equal((1, 0), reg.RegistrationCounts());
        Assert.False(r.Token.IsCancellationRequested);

        Assert.False(reg.Cancel("missing"));
        Assert.True(reg.Cancel("ex-1"));
        Assert.True(r.Token.IsCancellationRequested);
        // 取消后条目仍在，等登记方 Finish/Dispose 清理
        Assert.Equal(1, reg.RegistrationCounts().Tasks);

        r.Dispose();
        Assert.Equal((0, 0), reg.RegistrationCounts());
        Assert.False(reg.Cancel("ex-1"));
    }

    [Fact]
    public void RegisterInterrupt_invokes_on_cancel_or_immediately_if_already_cancelled()
    {
        var reg = new QueryCancelRegistry();
        using (QueryRegistration r = reg.Register("ex-1"))
        {
            int called = 0;
            reg.RegisterInterrupt("ex-1", () => called++);
            Assert.Equal((1, 1), reg.RegistrationCounts());
            reg.Cancel("ex-1");
            Assert.Equal(1, called);
            Assert.Equal((1, 0), reg.RegistrationCounts());
            // 再次取消不会重复调用中断
            reg.Cancel("ex-1");
            Assert.Equal(1, called);
        }

        using (reg.Register("ex-2"))
        {
            reg.Cancel("ex-2");
            int late = 0;
            reg.RegisterInterrupt("ex-2", () => late++);
            Assert.Equal(1, late);
        }

        int unknown = 0;
        reg.RegisterInterrupt("nope", () => unknown++);
        Assert.Equal(1, unknown);
    }

    [Fact]
    public void Task_kind_is_derived_from_client_session_suffix_unless_explicit()
    {
        var reg = new QueryCancelRegistry();
        using QueryRegistration a = reg.RegisterTask("a", QueryTaskMetadata.Query("c1", "db", "s1:count"));
        using QueryRegistration b = reg.RegisterTask("b", QueryTaskMetadata.Query("c1", "db", "s1:explain"));
        using QueryRegistration c = reg.RegisterTask("c", QueryTaskMetadata.Query("c1", "db", "s1:export"));
        using QueryRegistration d = reg.RegisterTask("d", QueryTaskMetadata.Query("c1", "db", "s1"));
        using QueryRegistration e = reg.RegisterTask("e", new QueryTaskMetadata { Kind = QueryTaskKind.Export, ExplicitKind = true, ConnectionId = "c1", ClientSessionId = "s1:count" });
        Assert.Equal(QueryTaskKind.Count, reg.TaskKind("a"));
        Assert.Equal(QueryTaskKind.Explain, reg.TaskKind("b"));
        Assert.Equal(QueryTaskKind.Export, reg.TaskKind("c"));
        Assert.Equal(QueryTaskKind.Query, reg.TaskKind("d"));
        Assert.Equal(QueryTaskKind.Export, reg.TaskKind("e"));
        Assert.Null(reg.TaskKind("zzz"));
    }

    [Fact]
    public void Scoped_cancel_and_diagnostics()
    {
        var reg = new QueryCancelRegistry();
        using QueryRegistration a = reg.RegisterTask("ex-a", new QueryTaskMetadata { ConnectionId = "conn-1", ClientSessionId = "ownerA:tab1", OwnerScope = "ownerA" });
        using QueryRegistration b = reg.RegisterTask("ex-b", new QueryTaskMetadata { ConnectionId = "conn-1", ClientSessionId = "ownerA:tab2", OwnerScope = "ownerB" });
        using QueryRegistration c = reg.RegisterTask("ex-c", new QueryTaskMetadata { ConnectionId = "conn-2", ClientSessionId = "ownerB:tab1", OwnerScope = "ownerC" });
        reg.RegisterInterrupt("ex-a", () => { });
        reg.SetPoolKey("ex-c", "pool-2");
        Assert.True(reg.IsPoolActive("pool-2"));
        Assert.False(reg.IsPoolActive("pool-1"));

        RunningQueryDiagnostics diag = reg.Diagnostics();
        Assert.Equal(["ex-a", "ex-b", "ex-c"], diag.ActiveExecutionIds.ToArray());
        Assert.Equal(2, diag.ActiveByConnection["conn-1"]);
        Assert.Equal(1, diag.ActiveByConnection["conn-2"]);
        Assert.Equal(1, diag.InterruptRegistrations);

        Assert.Equal(1, reg.CancelClientSession("ownerA:tab2"));
        Assert.True(b.Token.IsCancellationRequested);
        Assert.False(a.Token.IsCancellationRequested);

        Assert.Equal(1, reg.CancelOwnerScope("ownerA"));
        Assert.True(a.Token.IsCancellationRequested);
        Assert.False(c.Token.IsCancellationRequested);

        Assert.Equal(1, reg.CancelConnection("conn-2"));
        Assert.True(c.Token.IsCancellationRequested);
        // 未释放的登记在 CancelAll 时仍被逐项取消并计数（Cancel 对已登记项返回 true，已请求取消的项同样计入）
        int active = reg.Diagnostics().ActiveExecutionIds.Count;
        Assert.Equal(active, reg.CancelAll());
        using QueryRegistration d = reg.RegisterTask("ex-d", QueryTaskMetadata.Query("conn-3", null, "ownerD:tab1"));
        int active2 = reg.Diagnostics().ActiveExecutionIds.Count;
        Assert.Equal(active2, reg.CancelAll());
        Assert.True(d.Token.IsCancellationRequested);
        // 释放全部登记后：无活动任务，重复取消返回 0
        a.Dispose(); b.Dispose(); c.Dispose(); d.Dispose();
        Assert.Equal(0, reg.CancelAll());
        Assert.Empty(reg.Diagnostics().ActiveExecutionIds);
    }

    [Fact]
    public async Task Cancel_and_wait_reports_terminal_and_remembered_completion()
    {
        var reg = new QueryCancelRegistry();
        QueryRegistration r = reg.RegisterTask("ex-1", QueryTaskMetadata.Query("c1"), rememberCompletion: true);
        Task<CancellationWaitResult> waiting = reg.CancelAndWaitAsync("ex-1", TimeSpan.FromSeconds(5));
        Assert.False(waiting.IsCompleted);
        r.Token.Register(() => r.FinishWithDatabaseResult(new OperationCanceledException()));
        CancellationWaitResult res = await waiting;
        Assert.True(res.Requested);
        Assert.True(res.Terminal);

        // 记住终态：之后再查仍为 Terminal
        CancellationWaitResult again = await reg.WaitForCompletionAsync("ex-1", TimeSpan.FromMilliseconds(10));
        Assert.False(again.Requested);
        Assert.True(again.Terminal);
        Assert.Equal((0, 0), reg.RegistrationCounts());

        CancellationWaitResult unknown = await reg.CancelAndWaitAsync("nope", TimeSpan.FromMilliseconds(10));
        Assert.False(unknown.Requested);
        Assert.False(unknown.Terminal);
    }

    [Fact]
    public async Task Cancel_and_wait_times_out_when_not_terminal()
    {
        var reg = new QueryCancelRegistry();
        using QueryRegistration r = reg.RegisterTask("ex-slow", QueryTaskMetadata.Query("c1"));
        CancellationWaitResult res = await reg.CancelAndWaitAsync("ex-slow", TimeSpan.FromMilliseconds(100));
        Assert.True(res.Requested);
        Assert.False(res.Terminal);
        Assert.True(r.Token.IsCancellationRequested);
    }
}

public sealed class ResultPaginationTests
{
    [Theory]
    [InlineData(null, 100)]
    [InlineData(0, 100)]
    [InlineData(-5, 100)]
    [InlineData(1, 1)]
    [InlineData(250, 250)]
    [InlineData(2_000_000, 1_000_000)]
    public void Normalize_int_page_size(int? input, int expected)
    {
        Assert.Equal(expected, ResultPagination.NormalizePageSize(input));
        Assert.Equal(expected, ResultPagination.NormalizePageSize(input, ResultPagination.DefaultPageSize));
    }

    [Theory]
    [InlineData("500", 500)]
    [InlineData(" 250 ", 250)]
    [InlineData("abc", 100)]
    [InlineData("", 100)]
    [InlineData(null, 100)]
    [InlineData("0", 100)]
    [InlineData("-3", 100)]
    public void Normalize_string_page_size(string? input, int expected)
    {
        Assert.Equal(expected, ResultPagination.NormalizePageSize(input));
    }

    [Fact]
    public void Normalize_falls_back_to_clamped_fallback()
    {
        Assert.Equal(500, ResultPagination.NormalizePageSize("bad", 500));
        Assert.Equal(1_000_000, ResultPagination.NormalizePageSize((int?)null, 9_000_000));
        Assert.Equal(1, ResultPagination.NormalizePageSize((int?)-1, -9));
    }

    [Fact]
    public void Menu_options_include_custom_current_sorted_unique()
    {
        Assert.Equal([50, 100, 500, 1000], ResultPagination.MenuOptions().ToArray());
        Assert.Equal([50, 100, 250, 500, 1000], ResultPagination.MenuOptions(250).ToArray());
        Assert.Equal([50, 100, 500, 1000], ResultPagination.MenuOptions(100).ToArray());
        Assert.Equal([50, 100, 500, 1000, 2000], ResultPagination.MenuOptions(2000).ToArray());
        Assert.Equal([50, 100, 500, 1000], ResultPagination.MenuOptions(0).ToArray());
    }

    [Fact]
    public void Total_pages()
    {
        Assert.Null(ResultPagination.TotalPages(null, 100));
        Assert.Null(ResultPagination.TotalPages(-1, 100));
        Assert.Equal(1, ResultPagination.TotalPages(0, 100));
        Assert.Equal(1, ResultPagination.TotalPages(100, 100));
        Assert.Equal(2, ResultPagination.TotalPages(101, 100));
        Assert.Equal(3, ResultPagination.TotalPages(250, 100));
        Assert.Equal(1, ResultPagination.TotalPages(5, 0));
    }
}

public sealed class QueryCancelExecutionTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdeck-cancel-test-" + Guid.NewGuid().ToString("N"));

    private string DbPath => Path.Combine(_dir, "cancel.db");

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

    private async Task<(CoreHost Host, ConnectionConfig Config)> ConnectAsync()
    {
        var paths = new AppPaths(_dir);
        StateStore state = StateStore.OpenInMemory();
        CoreHost host = CoreHost.CreateInMemory(state, paths);
        ConnectionConfig cfg = host.Connections.SaveConfig(new ConnectionConfig { Id = "c1", Name = "本地", DbType = "sqlite", Database = DbPath });
        ConnectionResponse resp = await host.Connections.ConnectAsync(cfg);
        Assert.True(resp.Success, resp.Message);
        return (host, cfg);
    }

    [Fact]
    public async Task Sqlite_slow_query_is_cancelled_via_execution_id_and_recorded()
    {
        (CoreHost host, ConnectionConfig cfg) = await ConnectAsync();
        await using (host)
        {
            await host.Queries.ExecuteAsync("c1", "create table seed (n int)");
            await host.Queries.ExecuteAsync("c1", "insert into seed values (1)");

            const string slow = "WITH RECURSIVE cnt(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM cnt WHERE x < 4000000) SELECT count(*) FROM cnt CROSS JOIN seed";
            Task<QueryResult> running = host.Queries.ExecuteAsync("c1", slow, new QueryExecutionOptions(), null, CancellationToken.None, "ex-slow");
            // 等登记出现在注册表
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (host.RunningQueries.RegistrationCounts().Tasks == 0)
            {
                Thread.Sleep(5);
                Assert.True(sw.ElapsedMilliseconds < 5000, "执行未登记到运行中查询注册表。");
            }
            Assert.Equal("ex-slow", host.RunningQueries.Diagnostics().ActiveExecutionIds[0]);

            sw.Restart();
            await Task.Delay(50);
            CancellationWaitResult cancel = await host.RunningQueries.CancelAndWaitAsync("ex-slow", TimeSpan.FromSeconds(5));
            Assert.True(cancel.Requested);
            Assert.True(cancel.Terminal);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            Assert.True(sw.ElapsedMilliseconds < 5000, $"取消耗时过长：{sw.ElapsedMilliseconds} ms");
            Assert.Equal(0, host.RunningQueries.RegistrationCounts().Tasks);

            // 取消写入历史且状态为 cancelled
            Assert.Contains(host.History.List("c1"), h => h.Sql.Contains("WITH RECURSIVE", StringComparison.Ordinal) && h.Status == QueryStatus.Cancelled.ToString().ToLowerInvariant());
            // 连接仍可用
            QueryResult ok = await host.Queries.ExecuteAsync("c1", "select count(*) from seed");
            Assert.Equal("1", ok.Rows[0][0]);
        }
    }

    [Fact]
    public async Task Sqlite_cancel_token_directly_interrupts_blocking_query()
    {
        var driver = new SqliteDriver();
        ConnectionConfig cfg = new() { Id = "c1", Name = "t", DbType = "sqlite", Database = DbPath };
        await using IDatabaseSession s = await driver.ConnectAsync(cfg, new ConnectionEndpoint { FilePath = DbPath });
        using var cts = new CancellationTokenSource();
        Task<QueryResult> running = s.ExecuteQueryAsync(
            "WITH RECURSIVE cnt(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM cnt WHERE x < 3000000) SELECT sum(x) FROM cnt",
            new QueryExecutionOptions(), cts.Token);
        await Task.Delay(80);
        cts.Cancel();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.True(sw.ElapsedMilliseconds < 5000, $"中断耗时过长：{sw.ElapsedMilliseconds} ms");
        // 中断后同一会话可继续执行（sqlite3_interrupt 只影响当前语句）
        QueryResult again = await s.ExecuteQueryAsync("select 42 as v");
        Assert.Equal("42", again.Rows[0][0]);
    }

    [Fact]
    public async Task Sqlite_multi_statement_cancel_aborts_remaining_statements()
    {
        (CoreHost host, ConnectionConfig cfg) = await ConnectAsync();
        await using (host)
        {
            await host.Queries.ExecuteAsync("c1", "create table seed (n int)");
            string script = "select 1; WITH RECURSIVE cnt(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM cnt WHERE x < 4000000) SELECT count(*) FROM cnt; select 2;";
            Task<List<SqlStatementResult>> running = host.Queries.ExecuteMultiAsync("c1", script, new QueryExecutionOptions(), null, CancellationToken.None, "ex-multi");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (host.RunningQueries.RegistrationCounts().Tasks == 0)
            {
                Thread.Sleep(5);
                Assert.True(sw.ElapsedMilliseconds < 5000, "多语句执行未登记。");
            }
            await Task.Delay(50);
            CancellationWaitResult res = await host.RunningQueries.CancelAndWaitAsync("ex-multi", TimeSpan.FromSeconds(5));
            Assert.True(res.Requested);
            Assert.True(res.Terminal);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
    }

    [Fact]
    public async Task Table_data_page_reports_total_has_more_and_truncates_limit_plus_one()
    {
        (CoreHost host, ConnectionConfig cfg) = await ConnectAsync();
        await using (host)
        {
            await host.Queries.ExecuteAsync("c1", "create table items (id integer primary key, name text)");
            for (int i = 1; i <= 25; i++)
                await host.Queries.ExecuteAsync("c1", $"insert into items (name) values ('n{i}')");

            TableDataPage p1 = await host.Queries.GetTableDataPageAsync("c1", null, null, "items", 10, 0, "id");
            Assert.Equal(10, p1.PageSize);
            Assert.Equal(10, p1.Result.Rows.Count);
            Assert.Equal(25, p1.TotalRows);
            Assert.True(p1.HasMore);
            Assert.Equal(3, p1.TotalPages);
            Assert.Equal(1, p1.PageNumber);
            Assert.Equal("n1", p1.Result.Rows[0][1]);
            Assert.Equal("n10", p1.Result.Rows[9][1]);

            TableDataPage p3 = await host.Queries.GetTableDataPageAsync("c1", null, null, "items", 10, 20, "id");
            Assert.Equal(5, p3.Result.Rows.Count);
            Assert.False(p3.HasMore);
            Assert.Equal(25, p3.TotalRows);
            Assert.Equal(3, p3.PageNumber);
            Assert.Equal("n25", p3.Result.Rows[4][1]);

            TableDataPage empty = await host.Queries.GetTableDataPageAsync("c1", null, null, "items", 10, 100, "id");
            Assert.Empty(empty.Result.Rows);
            Assert.False(empty.HasMore);
            Assert.Equal(25, empty.TotalRows);

            // 带 where 条件时总数按过滤统计
            TableDataPage filtered = await host.Queries.GetTableDataPageAsync("c1", null, null, "items", 5, 0, "id", "id > 20");
            Assert.Equal(5, filtered.Result.Rows.Count);
            Assert.Equal(5, filtered.TotalRows);
            Assert.False(filtered.HasMore);

            // 非法页大小回退为默认 100
            TableDataPage def = await host.Queries.GetTableDataPageAsync("c1", null, null, "items", -1, 0, "id");
            Assert.Equal(ResultPagination.DefaultPageSize, def.PageSize);
            Assert.Equal(25, def.Result.Rows.Count);
            Assert.False(def.HasMore);
        }
    }
}
