using AwAUI.UI;
using DbDeck.App.Services;
using DbDeck.Core.Models;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.App.HeadlessTests;

// Headless 应用的 AppServices 使用进程级静态单例（AwAUI Stores.Default），多个 HeadlessApp 不能并行。
[Collection("headless-app")]
public sealed class AppSmokeTests
{
    static bool HasClass(Element e, string cls) => e.ClassName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls);

    static string TempDbPath()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dbdeck-headless-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "app.db");
    }

    static void UseInMemoryCore()
    {
        AppServices.CoreFactory = () => CoreHost.CreateInMemory();
    }

    static void TearDown()
    {
        AppServices.CoreFactory = null;
    }

    [Fact]
    public void Welcome_renders_shell_toolbar_and_statusbar()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp((int)DbDeckApplication.DefaultWindowSize.Width, (int)DbDeckApplication.DefaultWindowSize.Height);

            Assert.Equal(new AwAUI.Size(1024, 640), new AwAUI.Size(app.AppRoot.BoundingRect.Width, app.AppRoot.BoundingRect.Height));
            Assert.False(app.Shell.IsDark);
            Assert.True(app.Shell.SidebarVisible);
            Assert.Equal("welcome", app.Shell.ActiveView);
            Assert.Contains(app.All(), e => HasClass(e, "q-drawer"));
            Assert.Contains(app.All(), e => HasClass(e, "q-footer"));
            Assert.Contains("欢迎使用 DbDeck", app.RootElement.TextContent);

            // 工具栏按钮都在工具栏内可见
            var actions = app.All().Single(e => HasClass(e, "q-toolbar__actions"));
            var buttons = actions.Children.Where(c => HasClass(c, "td-toolbar-btn")).ToList();
            Assert.True(buttons.Count >= 4, "工具栏按钮数不符:\n" + app.Dump());
            var bounds = app.All().Single(e => HasClass(e, "q-toolbar")).BoundingRect;
            foreach (var b in buttons)
            {
                var r = b.BoundingRect;
                Assert.True(r.Width > 0 && r.Height > 0, $"按钮尺寸为 0: {b.TextContent} {r}");
                Assert.True(r.Right <= bounds.Right + 0.5, $"按钮超出工具栏右边界: {b.TextContent} {r} > {bounds}");
            }
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Dark_toggle_sidebar_toggle_and_view_switch()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            app.Click(HeadlessApp.ToolbarButton(app, "暗色"));
            Assert.True(app.Shell.IsDark);
            Assert.True(HasClass(app.AppRoot, "td-dark"), app.AppRoot.ClassName);
            app.Click(HeadlessApp.ToolbarButton(app, "亮色"));
            Assert.False(app.Shell.IsDark);
            Assert.False(HasClass(app.AppRoot, "td-dark"), app.AppRoot.ClassName);

            app.Click(HeadlessApp.ToolbarButton(app, "侧边栏"));
            Assert.False(app.Shell.SidebarVisible);
            Assert.DoesNotContain(app.All(), e => HasClass(e, "q-drawer"));
            app.Click(HeadlessApp.ToolbarButton(app, "侧边栏"));
            Assert.True(app.Shell.SidebarVisible);

            app.Click(HeadlessApp.ToolbarButton(app, "设置"));
            Assert.Equal("settings", app.Shell.ActiveView);
            Assert.Contains("设置", app.RootElement.TextContent);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Connection_dialog_opens_and_validates()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            app.Click(HeadlessApp.ToolbarButton(app, "新建连接"));
            Assert.True(app.Editor.IsOpen);
            Assert.Contains(app.All(), e => HasClass(e, "td-modal"));

            // dbx 两步式对话框：新建连接先进入数据库类型选择器，点击“下一步”才进入配置表单。
            Assert.Equal("select", app.Editor.DialogStep);
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__toolbar"));
            app.Click(app.All().First(e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == "下一步"));
            Assert.Equal("config", app.Editor.DialogStep);
            Assert.Contains(app.All(), e => HasClass(e, "td-conn-dialog__tabs"));

            // 仍要求填写数据库名的类型（如 PostgreSQL）留空时给出校验提示。
            app.Editor.SelectDbTypeFromPicker("postgres");
            app.Editor.Database = "";
            app.Click(app.All().First(e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == "保存"));
            Assert.True(app.Editor.IsOpen);
            Assert.Contains("数据库名不能为空", app.RootElement.TextContent);

            // MySQL 允许数据库名留空（使用服务器默认库）。
            app.Editor.DbType = "mysql";
            app.Editor.Database = "";
            Assert.NotNull(app.Editor.TryBuild(out _));

            // Redis 数据库编号必须是大于等于 0 的整数。
            app.Editor.DbType = "redis";
            app.Editor.Database = "abc";
            Assert.Null(app.Editor.TryBuild(out string? redisErr));
            Assert.Contains("整数编号", redisErr);
            app.Editor.Database = "";
            ConnectionConfig redisCfg = app.Editor.TryBuild(out _)!;
            Assert.NotNull(redisCfg);
            app.Editor.Database = "3";
            redisCfg = app.Editor.TryBuild(out _)!;
            Assert.Equal("3", redisCfg.Database);

            app.Editor.DbType = "sqlite";
            app.Editor.Database = TempDbPath();
            app.Editor.Name = "测试库";
            app.Editor.PortText = "";
            app.Click(app.All().First(e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == "保存"));
            Assert.False(app.Editor.IsOpen);
            Assert.Equal(1, app.Connections.ConfigCount);
            Assert.Contains(app.All(), e => e.TextContent.Contains("测试库", StringComparison.Ordinal) && HasClass(e, "td-tree-node"));
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Connect_sqlite_run_query_and_browse_table()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            string dbPath = TempDbPath();
            app.Editor.OpenNew("sqlite", AppServices.Core.ConnectionTypes.All);
            app.Editor.DbType = "sqlite";
            app.Editor.Database = dbPath;
            app.Editor.Name = "本地SQLite";
            app.Editor.PortText = "";
            var config = app.Editor.TryBuild(out string? err);
            Assert.NotNull(config);
            Assert.Null(err);

            app.Editor.Close();
            var saved = app.Connections.Save(config!, false);
            var connecting = app.Connections.ConnectAsync(saved);
            WaitTask(() => connecting.IsCompleted);
            ConnectionResponse resp = Unwrap(connecting);
            Assert.True(resp.Success, resp.Message);
            app.WaitUntil(() => app.Connections.IsConnected(saved.Id));

            // 通过 UI 状态切换到查询视图并执行 SQL
            app.Query.BindConnection(saved, keepSql: false);
            app.Shell.SelectView("query");
            app.Query.SqlText = "create table if not exists t(id integer primary key, name text); insert into t(name) values ('a'), ('b');";
            var first = app.Query.ExecuteAsync();
            WaitTask(() => first.IsCompleted);
            app.WaitUntil(() => app.Query.ResultStatus is "成功" or "失败");
            Assert.Equal("成功", app.Query.ResultStatus);
            Assert.Equal("", app.Query.ResultError);

            app.Query.SqlText = "select id, name from t order by id;";
            app.Query.ResultVersion = 0;
            var second = app.Query.ExecuteAsync();
            WaitTask(() => second.IsCompleted);
            app.WaitUntil(() => app.Query.Result is not null && app.Query.ResultStatus == "成功");
            Assert.Equal(2, app.Query.Result!.Columns.Count);
            Assert.Equal(2, app.Query.Result.Rows.Count);
            Assert.Equal("a", app.Query.Result.Rows[0][1]);

            // 表数据浏览
            var tablesTask = app.Connections.LoadTablesAsync(saved.Id);
            WaitTask(() => tablesTask.IsCompleted);
            app.WaitUntil(() => app.Connections.TablesOf(saved.Id).Count > 0);
            Assert.Contains(app.Connections.TablesOf(saved.Id), t => t.ObjectName == "t");

            var dataTask = app.Query.LoadTableDataAsync(saved.Id, "t", 0);
            WaitTask(() => dataTask.IsCompleted);
            app.WaitUntil(() => app.Query.DataResult is not null);
            Assert.Equal(2, app.Query.DataResult!.Rows.Count);
            Assert.Contains("共 2 行", app.Query.DataSummary);

            app.Connections.SetActiveTable(saved.Id, "t");
            app.Shell.SelectView("data");
            app.Platform.RunFrame();
            Assert.Equal("data", app.Shell.ActiveView);
            Assert.Contains(app.All(), e => HasClass(e, "td-data-view"));
            Assert.Contains("表：t", app.RootElement.TextContent);

            // 执行记录写入历史
            Assert.Contains(app.Query.History, h => h.Sql.Contains("select id, name from t", StringComparison.Ordinal));
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    static T Unwrap<T>(Task<T> task)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            Thread.Sleep(2);
            if (sw.ElapsedMilliseconds > 10000) throw new TimeoutException("等待异步操作超时。");
        }
        return task.GetAwaiter().GetResult();
    }

    static void WaitTask(Func<bool> completed, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!completed())
        {
            Thread.Sleep(2);
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("等待异步操作超时。");
        }
    }
}
