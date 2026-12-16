using AwAUI.Headless;
using AwAUI.UI;
using DbDeck.App.Services;
using DbDeck.Core.Models;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.App.HeadlessTests;

// Headless 应用的 AppServices 使用进程级静态单例（AwAUI Stores.Default），多个 HeadlessApp 不能并行。
[Collection("headless-app")]
public sealed class CancelPagingTests
{
    static bool HasClass(Element e, string cls) => e.ClassName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls);

    static void UseInMemoryCore() => AppServices.CoreFactory = () => CoreHost.CreateInMemory();

    static void TearDown() => AppServices.CoreFactory = null;

    static string TempDbPath()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dbdeck-cancel-headless-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "app.db");
    }

    /// <summary>直接派发点击（不经过命中测试），用于视口外或文字节点内部的按钮。</summary>
    static void ClickElement(HeadlessApp app, Element target)
    {
        app.Root.Input.Click(target, target.BoundingRect.Center);
        app.Platform.RunFrame();
    }

    static Element ButtonByText(HeadlessApp app, string text) =>
        app.All().First(e => e.ClassName.Contains("q-btn", StringComparison.Ordinal) && e.TextContent.Trim() == text);

    static void WaitTask(Func<bool> completed, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!completed())
        {
            Thread.Sleep(2);
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("等待异步操作超时。");
        }
    }

    static ConnectionConfig ConnectSqlite(HeadlessApp app, string dbPath, string name = "本地SQLite")
    {
        app.Editor.OpenNew("sqlite", AppServices.Core.ConnectionTypes.All);
        app.Editor.DbType = "sqlite";
        app.Editor.Database = dbPath;
        app.Editor.Name = name;
        app.Editor.PortText = "";
        ConnectionConfig config = app.Editor.TryBuild(out string? err)!;
        Assert.NotNull(config);
        Assert.Null(err);
        app.Editor.Close();
        ConnectionConfig saved = app.Connections.Save(config, false);
        Task<ConnectionResponse> connecting = app.Connections.ConnectAsync(saved);
        WaitTask(() => connecting.IsCompleted);
        ConnectionResponse resp = connecting.GetAwaiter().GetResult();
        Assert.True(resp.Success, resp.Message);
        app.WaitUntil(() => app.Connections.IsConnected(saved.Id));
        return saved;
    }

    [Fact]
    public void Query_toolbar_execute_cancel_button_flow()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            ConnectionConfig cfg = ConnectSqlite(app, TempDbPath());
            app.Query.BindConnection(cfg, keepSql: false);
            app.Shell.SelectView("query");
            app.Platform.RunFrame();

            // 初始：执行按钮显示「▶ 执行」
            Element exec = app.All().First(e => e.ClassName.Contains("q-btn", StringComparison.Ordinal) && e.TextContent.Contains("执行", StringComparison.Ordinal));
            Assert.Equal("▶ 执行", exec.TextContent.Trim());
            Assert.DoesNotContain(app.All(), e => HasClass(e, "td-stop-btn"));
            Assert.DoesNotContain("加载中", app.RootElement.TextContent);

            // 点击执行普通查询：完成后恢复“▶ 执行”，结果为成功
            app.Query.SqlText = "select 1 as one;";
            app.Query.ResultStatus = "";
            ClickElement(app, exec);
            WaitTaskPendingOrDone(app, () => app.Query.ResultStatus is "成功" or "失败");
            app.WaitUntil(() => !app.Query.IsExecuting && app.Query.ResultStatus == "成功");
            app.Platform.RunFrame();
            Element exec2 = app.All().First(e => e.ClassName.Contains("q-btn", StringComparison.Ordinal) && e.TextContent.Contains("执行", StringComparison.Ordinal));
            Assert.Equal("▶ 执行", exec2.TextContent.Trim());

            // 慢查询执行中：按钮变为「■ 停止」并出现加载中状态
            app.Query.SqlText = "WITH RECURSIVE cnt(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM cnt WHERE x < 4000000) SELECT sum(x) FROM cnt";
            app.Query.CancelRequestCount = 0;
            ClickElement(app, exec2);
            app.WaitUntil(() => app.Query.IsExecuting);
            app.WaitUntil(() => app.All().Any(e => HasClass(e, "td-stop-btn")));
            app.Platform.RunFrame();
            Element stop = app.All().First(e => HasClass(e, "td-stop-btn"));
            Assert.Equal("■ 停止", stop.TextContent.Trim());
            Assert.Equal("停止执行", stop.GetAttribute("title"));
            Assert.Contains(app.All(), e => HasClass(e, "td-exec-status") && e.TextContent.Contains("加载中", StringComparison.Ordinal));

            // 点击停止：出现“正在停止...”，最终状态“已取消”，不产生未处理异常
            ClickElement(app, stop);
            app.WaitUntil(() => !app.Query.IsExecuting, 20000);
            app.WaitUntil(() => app.Query.ResultStatus == "已取消", 20000);
            Assert.Equal(1, app.Query.CancelRequestCount);
            Assert.False(app.Query.IsCancelling);
            Assert.Equal("", app.Query.ResultError);
            app.Platform.RunFrame();
            Assert.DoesNotContain(app.All(), e => HasClass(e, "td-stop-btn"));
            Assert.Equal("▶ 执行", ButtonByText(app, "▶ 执行").TextContent.Trim());
            Assert.Contains(app.All(), e => HasClass(e, "td-result-info__status") && HasClass(e, "td-result-Cancel"));
            Assert.DoesNotContain("正在停止", app.RootElement.TextContent);
            Assert.Empty(app.UnhandledErrors);

            // 取消后连接仍可继续执行
            app.Query.SqlText = "select 7 as v;";
            ClickElement(app, ButtonByText(app, "▶ 执行"));
            app.WaitUntil(() => !app.Query.IsExecuting && app.Query.ResultStatus == "成功");
            Assert.Equal("7", app.Query.Result!.Rows[0][0]);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    static void TypeInto(HeadlessApp app, InputElement input, string text)
    {
        Assert.True(input.Focus());
        input.SelectAll();
        app.Platform.RunFrame();
        app.Window.HeadlessTextInput.CommitComposition(text);
        app.Platform.RunFrame();
        Assert.Equal(text, input.Value);
    }

    static void WaitTaskPendingOrDone(HeadlessApp app, Func<bool> condition, int timeoutMs = 15000)
    {
        app.WaitUntil(condition, timeoutMs);
    }

    [Fact]
    public void Data_view_paging_buttons_page_size_and_custom_row_count()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            ConnectionConfig cfg = ConnectSqlite(app, TempDbPath());
            app.Query.BindConnection(cfg, keepSql: false);
            app.Query.SqlText = "create table nums (id integer primary key, name text); " +
                string.Concat(Enumerable.Range(1, 120).Select(i => $"insert into nums(name) values ('n{i}');"));
            var multi = app.Query.ExecuteAsync();
            WaitTask(() => multi.IsCompleted);
            app.WaitUntil(() => !app.Query.IsExecuting);

            var tablesTask = app.Connections.LoadTablesAsync(cfg.Id);
            WaitTask(() => tablesTask.IsCompleted);
            app.WaitUntil(() => app.Connections.TablesOf(cfg.Id).Count > 0);
            app.Connections.SetActiveTable(cfg.Id, "nums");
            app.Query.DataPageSize = 50;
            app.Shell.SelectView("data");
            app.Platform.RunFrame();
            var dataTask = app.Query.LoadTableDataAsync(cfg.Id, "nums", 0);
            WaitTask(() => dataTask.IsCompleted);
            app.WaitUntil(() => app.Query.DataResult is not null && app.Query.DataTotalRows == 120);
            app.Platform.RunFrame();

            // 页大小固定选项按钮：50/100/500/1000 行/页，当前 50 高亮
            Assert.Contains(app.All(), e => HasClass(e, "td-chip-btn") && e.TextContent.Trim() == "50 行/页" && HasClass(e, "q-btn--primary"));
            Assert.Contains(app.All(), e => HasClass(e, "td-chip-btn") && e.TextContent.Trim() == "1000 行/页");
            Assert.Contains("共 120 行", app.RootElement.TextContent);
            Assert.Equal(50, app.Query.DataResult!.Rows.Count);
            Assert.Equal("第 1 / 3 页", PageLabel(app));
            Assert.Equal("n1", app.Query.DataResult.Rows[0][1]);

            // 下一页（直接派发点击按钮）
            ClickElement(app, ButtonByText(app, "下一页"));
            app.WaitUntil(() => !app.Query.DataLoading && app.Query.DataOffset == 50 && app.Query.DataResult is not null);
            app.WaitUntil(() => app.Query.DataResult!.Rows.Count == 50);
            app.Platform.RunFrame();
            Assert.Equal("第 2 / 3 页", PageLabel(app));
            Assert.Equal("n51", app.Query.DataResult!.Rows[0][1]);
            Assert.False(HasClass(ButtonByText(app, "上一页"), "td-btn-disabled"));

            // 下一页到第 3 页（20 行）后下一页/末页禁用
            ClickElement(app, ButtonByText(app, "下一页"));
            app.WaitUntil(() => !app.Query.DataLoading && app.Query.DataOffset == 100 && app.Query.DataResult is { Rows.Count: 20 });
            app.Platform.RunFrame();
            Assert.Equal("第 3 / 3 页", PageLabel(app));
            Assert.True(HasClass(ButtonByText(app, "下一页"), "td-btn-disabled"), ButtonByText(app, "下一页").ClassName);
            Assert.True(HasClass(ButtonByText(app, "末页"), "td-btn-disabled"), ButtonByText(app, "末页").ClassName);

            // 首页
            ClickElement(app, ButtonByText(app, "首页"));
            app.WaitUntil(() => !app.Query.DataLoading && app.Query.DataOffset == 0 && app.Query.DataResult is not null);
            // 刚运行完帧（按钮仍处于禁用态）时点击可能不触发重新加载，需等帧内重新启用后再点
            if (app.Query.DataResult!.Rows.Count == 20)
            {
                app.Platform.RunFrame();
                ClickElement(app, ButtonByText(app, "首页"));
                app.WaitUntil(() => !app.Query.DataLoading && app.Query.DataOffset == 0 && app.Query.DataResult is not null);
            }
            app.WaitUntil(() => app.Query.DataResult!.Rows.Count == 50 && app.Query.DataResult.Rows[0][1] == "n1");
            app.Platform.RunFrame();
            Assert.Equal("第 1 / 3 页", PageLabel(app));
            Assert.True(HasClass(ButtonByText(app, "上一页"), "td-btn-disabled"), ButtonByText(app, "上一页").ClassName);
            Assert.True(HasClass(ButtonByText(app, "首页"), "td-btn-disabled"), ButtonByText(app, "首页").ClassName);

            // 末页
            ClickElement(app, ButtonByText(app, "末页"));
            app.WaitUntil(() => !app.Query.DataLoading && app.Query.DataOffset == 100 && app.Query.DataResult is { Rows.Count: 20 });
            app.Platform.RunFrame();
            Assert.Equal("第 3 / 3 页", PageLabel(app));

            // 固定页大小按钮 100 行/页：回到第一页，共 2 页
            ClickElement(app, ButtonByText(app, "100 行/页"));
            app.WaitUntil(() => !app.Query.DataLoading && app.Query.DataPageSize == 100 && app.Query.DataOffset == 0 && app.Query.DataResult is { Rows.Count: 100 });
            app.Platform.RunFrame();
            Assert.Equal("第 1 / 2 页", PageLabel(app));
            Assert.Contains(app.All(), e => HasClass(e, "td-chip-btn") && e.TextContent.Trim() == "100 行/页" && HasClass(e, "q-btn--primary"));

            // 自定义行数输入 + 确定：30 行/页 → 4 页，菜单选项包含自定义值 30
            InputElement custom = app.All().OfType<InputElement>().First(e => HasClass(e, "td-page-size-custom"));
            TypeInto(app, custom, "30");
            app.Platform.RunFrame();
            ClickElement(app, ButtonByText(app, "确定"));
            app.WaitUntil(() => !app.Query.DataLoading && app.Query.DataPageSize == 30 && app.Query.DataResult is { Rows.Count: 30 });
            app.Platform.RunFrame();
            Assert.Equal("第 1 / 4 页", PageLabel(app));
            Assert.Contains(app.All(), e => HasClass(e, "td-chip-btn") && e.TextContent.Trim() == "30 行/页" && HasClass(e, "q-btn--primary"));

            // 自定义非法值回退到当前页大小
            TypeInto(app, custom, "abc");
            app.Platform.RunFrame();
            ClickElement(app, ButtonByText(app, "确定"));
            app.WaitUntil(() => !app.Query.DataLoading && app.Query.DataResult is not null);
            Assert.Equal(30, app.Query.DataPageSize);

            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    /// <summary>页信息标签（“第 x / N 页”）。</summary>
    static string PageLabel(HeadlessApp app) =>
        app.All().First(e => e.GetType().Name == "TextNodeElement" && System.Text.RegularExpressions.Regex.IsMatch(e.TextContent.Trim(), @"^第 \d+( / \d+)? 页$")).TextContent.Trim();
}
