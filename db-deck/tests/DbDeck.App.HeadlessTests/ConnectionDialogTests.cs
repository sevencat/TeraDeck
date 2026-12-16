using AwAUI.UI;
using DbDeck.App.Services;
using DbDeck.Core.Models;
using DbDeck.Core.Services;
using Xunit;

namespace DbDeck.App.HeadlessTests;

// Headless 应用的 AppServices 使用进程级静态单例（AwAUI Stores.Default），多个 HeadlessApp 不能并行。
[Collection("headless-app")]
public sealed class ConnectionDialogTests
{
    // Element.ClassName 每次读取都会重新分配；在 LINQ 谓词里链式调用时会出现字符串比较结果错乱，先取到局部变量再比较。
    static bool HasClass(Element e, string cls) => HasClassText(e.ClassName, cls);

    static bool HasClassText(string c, string cls) => c.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls);

    /// <summary>
    /// 沿 <c>FirstChild → NextSibling</c> 链取同级节点（按读取顺序，不排序、不缓存）。
    /// AwAUI 的 <c>Element.Children</c> 在重渲染后的列表项上会返回陈旧/不一致的结果，读取同级列表一律走这条链。
    /// </summary>
    static List<Element> SiblingChain(Element first)
    {
        var list = new List<Element>();
        for (Element? e = first; e != null; e = e.NextSibling) list.Add(e);
        return list;
    }

    static IReadOnlyList<Element> AllTabs(HeadlessApp app)
    {
        // 先从任一标签文字向上找到标签栏容器，再沿容器的 FirstChild → NextSibling 链枚举同级标签。
        Element? container = null;
        foreach (var label in new[] { "连接信息", "TLS/SSL", "隧道/代理", "高级" })
        {
            var node = app.All().FirstOrDefault(e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == label && e.Parent?.Parent != null && HasClassText(e.Parent!.Parent!.ClassName, "td-conn-tab"));
            if (node != null) { container = node.Parent!.Parent!.Parent; break; }
        }
        Assert.NotNull(container);
        Element? first = container!.FirstChild;
        Assert.NotNull(first);
        return SiblingChain(first!);
    }

    /// <summary>把配置对话框的滚动内容区滚回顶部（窗口较矮时下方内容/标签栏会被滚出视口）。</summary>
    static void ScrollDialogContentToTop(HeadlessApp app)
    {
        app.All().First(e => HasClass(e, "td-conn-dialog__content")).GetScrollContainer()?.JumpTo(0, 0);
    }

    /// <summary>窗口较矮时内容区可能滚出视口；把目标滚到内容区后再读取标签状态并点击。</summary>
    static void ScrollIntoDialogContent(Element target)
    {
        if (target.GetScrollContainer() is { } scroll) scroll.JumpTo(0, Math.Clamp(target.BoundingRect.Y - 80, 0, scroll.MaxOffset.Y));
    }

    /// <summary>返回当前配置对话框的标签页（按屏幕 x 从左到右）：先把标签栏滚回视口再沿同级链读取。</summary>
    static List<Element> VisibleTabs(HeadlessApp app)
    {
        if (app.Editor.DialogStep != "config") return new List<Element>();
        ScrollDialogContentToTop(app);
        app.Platform.RunFrame();
        return AllTabs(app).ToList();
    }

    static string[] VisibleTabLabels(HeadlessApp app) => VisibleTabs(app).Select(e => e.TextContent.Trim()).ToArray();

    static string TempDbPath(string name = "app.db")
    {
        string dir = Path.Combine(Path.GetTempPath(), "dbdeck-headless-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    static void UseInMemoryCore() => AppServices.CoreFactory = () => CoreHost.CreateInMemory();

    static void TearDown() => AppServices.CoreFactory = null;

    /// <summary>文本完全匹配的最内层文本节点（按钮/标签块内文字）。</summary>
    static Element TextNode(HeadlessApp app, string text) =>
        app.All().First(e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == text);

    static void OpenNew(HeadlessApp app)
    {
        app.Click(HeadlessApp.ToolbarButton(app, "新建连接"));
        Assert.True(app.Editor.IsOpen);
    }

    static void EnterConfig(HeadlessApp app, string dbType)
    {
        app.Editor.SelectDbTypeFromPicker(dbType);
        app.Platform.RunFrame();
        app.Click(TextNode(app, "下一步"));
        Assert.Equal("config", app.Editor.DialogStep);
    }

    static Element PickerCategoryButton(HeadlessApp app, string title) =>
        app.All().First(e => HasClass(e, "td-settings__cat") && e.TextContent.Trim() == title);

    /// <summary>标签页按屏幕 x 从左到右排列。</summary>
    static string[] TabLabels(HeadlessApp app) => AllTabs(app).Select(e => e.TextContent.Trim()).ToArray();

    /// <summary>把目标滚进配置对话框的滚动内容区（窗口较矮时下方字段默认在视口外）。</summary>
    static void ClickInDialogContent(HeadlessApp app, Element target)
    {
        ScrollIntoDialogContent(target);
        app.Platform.RunFrame();
        app.Click(target);
    }

    static Element ConfigTabButton(HeadlessApp app, string label) =>
        AllTabs(app).First(e => e.TextContent.Trim() == label);

    /// <summary>选择器列表行：用行容器（.td-picker__list/.td-picker__grid）的首个节点 + NextSibling 链枚举，避免 Children 漏项。</summary>
    static List<Element> PickerItems(HeadlessApp app, string itemClass, string wrapperClass)
    {
        var wrapper = app.All().FirstOrDefault(e => HasClass(e, wrapperClass));
        Assert.NotNull(wrapper);
        Element? first = wrapper!.FirstChild;
        return first == null ? new List<Element>() : SiblingChain(first);
    }

    /// <summary>
    /// 从包裹节点（.td-picker__row-wrap / .td-picker__tile-wrap）的 <c>FirstChild → NextSibling</c> 链上同时取出行/卡片与星标按钮。
    /// 每次读取都走链式属性而不做缓存，避免测试里 <c>Element.Children</c> 与链式访问结果不一致。
    /// </summary>
    static (Element Item, Element Star) FindPickerItemAndStar(HeadlessApp app, string itemClass, string wrapperClass, string label)
    {
        // 每次都从根重新定位包装节点，再沿链读取子节点（重渲染后可能换到新的包装节点）。
        foreach (var wrap in PickerItems(app, itemClass, wrapperClass))
        {
            Element? item = null, star = null;
            for (Element? c = wrap.FirstChild; c != null; c = c.NextSibling)
            {
                if (HasClass(c, itemClass)) item = c;
                else if (HasClass(c, "td-picker__star")) star = c;
            }
            if (item != null && star != null && item.TextContent.Contains(label, StringComparison.Ordinal)) return (item, star);
        }
        throw new InvalidOperationException($"未找到选择器项：{label}");
    }

    static Element PickerTile(HeadlessApp app, string label) => FindPickerItemAndStar(app, "td-picker__tile", "td-picker__grid", label).Item;

    [Fact]
    public void New_connection_opens_picker_with_categories_and_reachable_types()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            Assert.Equal("select", app.Editor.DialogStep);
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__toolbar"));
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__search"));

            // 配置步的按钮在选择器步骤下不应出现。
            Assert.DoesNotContain(app.All(), e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == "保存");

            // 默认分类（MySQL → 关系型数据库）下应能看到 MySQL 卡片。
            Assert.Equal("关系型数据库", PickerCategoryButton(app, "关系型数据库").TextContent.Trim());
            Assert.True(HasClass(PickerCategoryButton(app, "关系型数据库"), "td-settings__cat--active"));
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__tile") && e.TextContent.Contains("MySQL", StringComparison.Ordinal));

            // 切到文档/缓存/检索分类，Redis 必须可见（此前映射为 nosql 会导致该分类空白）。
            app.Click(PickerCategoryButton(app, "文档/缓存/检索"));
            Assert.Equal("document", app.Editor.PickerCategory);
            Assert.True(HasClass(PickerCategoryButton(app, "文档/缓存/检索"), "td-settings__cat--active"));
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__tile") && e.TextContent.Contains("Redis", StringComparison.Ordinal));

            // 每个分类都至少有一个类型，或属于预期内的空分类（国产/时序等取决于描述符装载）。
            app.Click(PickerCategoryButton(app, "轻量数据库"));
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__tile") && e.TextContent.Contains("SQLite", StringComparison.Ordinal));

            // 点击卡片选中类型，底部“已选择”随之更新。
            app.Click(PickerTile(app, "SQLite"));
            Assert.Equal("sqlite", app.Editor.DbType);
            Assert.Contains("已选择", app.All().First(e => e.TextContent.Trim().StartsWith("已选择", StringComparison.Ordinal)).TextContent);
            Assert.Contains("SQLite", app.All().First(e => e.TextContent.Trim().StartsWith("已选择", StringComparison.Ordinal)).TextContent);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Picker_view_toggle_favorites_and_search_work()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            Assert.Equal("icon", app.Editor.PickerView);

            // 视图切换：图标 → 列表。
            app.Click(TextNode(app, "☰"));
            Assert.Equal("list", app.Editor.PickerView);
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__list"));
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__row") && e.TextContent.Contains("MySQL", StringComparison.Ordinal));
            // 列表行的星标：是列表行的兄弟节点，叠在行右上角（不随正文换行错位）。
            var (pgRow, rowStar) = FindPickerItemAndStar(app, "td-picker__row", "td-picker__list", "PostgreSQL");
            Assert.True(pgRow.BoundingRect.Contains(rowStar.BoundingRect.Center));
            Assert.True(rowStar.BoundingRect.X + rowStar.BoundingRect.Width >= pgRow.BoundingRect.X + pgRow.BoundingRect.Width - 16);
            app.Click(rowStar);
            Assert.Contains("postgres", app.Editor.FavoriteDbTypes);
            app.Click(TextNode(app, "▦"));
            Assert.Equal("icon", app.Editor.PickerView);

            // 卡片视图：MySQL 卡片右上角的星标同样叠在卡片内。
            var (mysqlTile, tileStar) = FindPickerItemAndStar(app, "td-picker__tile", "td-picker__grid", "MySQL");
            Assert.True(mysqlTile.BoundingRect.Contains(tileStar.BoundingRect.Center));

            // 收藏：点击星标把 MySQL、PostgreSQL 加入常用；常用分类里能看到它们。
            app.Click(tileStar);
            Assert.Contains("mysql", app.Editor.FavoriteDbTypes);
            var (pgTile, pgStar) = FindPickerItemAndStar(app, "td-picker__tile", "td-picker__grid", "PostgreSQL");
            app.Click(pgStar);
            Assert.Contains("postgres", app.Editor.FavoriteDbTypes);
            app.Click(PickerCategoryButton(app, "常用"));
            Assert.Equal("favorites", app.Editor.PickerCategory);
            Assert.True(HasClass(PickerCategoryButton(app, "常用"), "td-settings__cat--active"));
            var favLabels = PickerItems(app, "td-picker__tile", "td-picker__grid").Select(e => e.TextContent).ToList();
            Assert.Contains(favLabels, t => t.Contains("MySQL", StringComparison.Ordinal));
            Assert.Contains(favLabels, t => t.Contains("PostgreSQL", StringComparison.Ordinal));
            // 在常用里取消收藏 MySQL，只剩 PostgreSQL；再切列表视图取消最后一个，回到常用空态。
            app.Click(FindPickerItemAndStar(app, "td-picker__tile", "td-picker__grid", "MySQL").Star);
            Assert.DoesNotContain("mysql", app.Editor.FavoriteDbTypes);
            Assert.Contains("postgres", app.Editor.FavoriteDbTypes);
            Assert.DoesNotContain(PickerItems(app, "td-picker__tile", "td-picker__grid").Select(e => e.TextContent), t => t.Contains("MySQL", StringComparison.Ordinal));
            app.Editor.PickerView = "list";
            app.Platform.RunFrame();
            app.Click(FindPickerItemAndStar(app, "td-picker__row", "td-picker__list", "PostgreSQL").Star);
            Assert.Empty(app.Editor.FavoriteDbTypes);
            var emptyTitle = TextNode(app, "暂无常用数据库");
            Assert.True(HasClass(emptyTitle, "td-picker__empty-title"));
            Assert.True(HasClass(TextNode(app, "点击数据库旁的星标将其添加到常用").Parent!, "td-picker__empty"));
            app.Editor.PickerView = "icon";
            app.Editor.SelectCategory("sql");
            app.Platform.RunFrame();

            // 搜索跨分类匹配并显示分组标题与分类小字。
            app.Editor.PickerView = "list";
            app.Platform.RunFrame();
            app.Editor.PickerSearch = "postgres";
            app.Platform.RunFrame();
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__heading") && e.TextContent.Trim() == "搜索结果");
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__section-title") && e.TextContent.Trim() == "关系型数据库");
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__row") && e.TextContent.Contains("PostgreSQL", StringComparison.Ordinal));

            // 无匹配时显示空态，且“下一步”不可用（样式置灰，点击不进入配置步）。
            app.Editor.PickerSearch = "zzzz-no-such-db";
            app.Platform.RunFrame();
            Assert.Contains(app.All(), e => HasClass(e, "td-picker__empty-title") && e.TextContent.Contains("没有匹配的数据库", StringComparison.Ordinal));
            Element next = app.All().First(e => HasClass(e, "q-btn") && e.TextContent.Trim() == "下一步");
            Assert.True(HasClass(next, "td-btn-disabled"));

            // 清空搜索后点击“下一步”进入配置步。
            app.Editor.PickerSearch = "";
            app.Platform.RunFrame();
            app.Click(TextNode(app, "下一步"));
            Assert.Equal("config", app.Editor.DialogStep);
            Assert.Contains(app.All(), e => HasClass(e, "td-conn-dialog--config"));
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Config_tabs_follow_db_type_and_back_to_picker_works()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            EnterConfig(app, "mysql");
            Assert.Equal("新建连接", app.All().First(e => HasClass(e, "q-card__title") && e.Parent != null && HasClass(e.Parent, "td-conn-dialog__head")).TextContent.Trim());
            var dlg = app.All().First(e => HasClass(e, "td-conn-dialog--config"));
            Assert.Equal(new[] { "连接信息", "TLS/SSL", "隧道/代理", "高级" }, TabLabels(app));

            // 点击标签页切换内容，激活态随之移动。窗口较矮时标签栏会被内容区滚出视口，
            // 因此先滚回可见再读取激活态与点击。
            var tabsBefore = VisibleTabs(app);
            Assert.Equal(new[] { "连接信息" }, tabsBefore.Where(e => HasClass(e, "td-conn-tab--active")).Select(e => e.TextContent.Trim()).ToArray());
            app.Click(VisibleTabs(app).First(e => e.TextContent.Trim() == "高级"));
            Assert.Equal("advanced", app.Editor.ConfigTab);
            var tabsNow = VisibleTabs(app);
            Assert.Equal(new[] { "连接信息", "TLS/SSL", "隧道/代理", "高级" }, tabsNow.Select(e => e.TextContent.Trim()).ToArray());
            Assert.Equal(new[] { "高级" }, tabsNow.Where(e => HasClass(e, "td-conn-tab--active")).Select(e => e.TextContent.Trim()).ToArray());
            Assert.Contains(app.All(), e => HasClass(e, "td-cform__section") && e.TextContent.Trim() == "连接行为");

            // 新建连接时“上一步”返回选择器。
            ScrollDialogContentToTop(app);
            app.Platform.RunFrame();
            app.Click(TextNode(app, "上一步"));
            Assert.Equal("select", app.Editor.DialogStep);
            app.Editor.GoToConnectionStep("sqlite");
            app.Platform.RunFrame();
            Assert.Equal(new[] { "连接信息", "隧道/代理", "高级" }, VisibleTabLabels(app));

            app.Editor.GoToConnectionStep("redis");
            app.Platform.RunFrame();
            Assert.Equal(new[] { "连接信息", "TLS/SSL", "隧道/代理", "高级" }, VisibleTabLabels(app));
            Assert.Contains(app.All(), e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == "数据库编号");

            // 新建连接的页脚按钮：测试 / 保存 / 保存并连接 / 取消。
            Assert.Contains(app.All(), e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == "测试");
            Assert.Contains(app.All(), e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == "保存");
            Assert.Contains(app.All(), e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == "保存并连接");
            Assert.Contains(app.All(), e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == "取消");
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Connection_url_parses_into_form_fields()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            EnterConfig(app, "mysql");
            app.Editor.ConnectionUrlInput = "postgresql://alice:s3cret@db.example.com:6543/shop?sslmode=require";
            app.Platform.RunFrame();
            app.Click(TextNode(app, "解析连接 URL"));
            Assert.Equal("postgres", app.Editor.DbType);
            Assert.Equal("db.example.com", app.Editor.Host);
            Assert.Equal("6543", app.Editor.PortText);
            Assert.Equal("alice", app.Editor.Username);
            Assert.Equal("s3cret", app.Editor.Password);
            Assert.Equal("shop", app.Editor.Database);
            Assert.Equal("sslmode=require", app.Editor.UrlParams);
            // URL 解析出参数后，生成 URL 预览按当前表单值拼接（密码掩码）。
            Assert.Contains(app.All(), e => HasClass(e, "td-cform__readonly") && e.TextContent.Contains("postgresql://alice:******@db.example.com:6543/shop", StringComparison.Ordinal));

            app.Editor.ConnectionUrlInput = "sqlite:///data/app.db";
            app.Platform.RunFrame();
            app.Click(TextNode(app, "解析连接 URL"));
            Assert.Equal("sqlite", app.Editor.DbType);
            Assert.Equal("data/app.db", app.Editor.Database);

            app.Editor.ConnectionUrlInput = "not a url";
            app.Platform.RunFrame();
            app.Click(TextNode(app, "解析连接 URL"));
            Assert.Contains("解析连接 URL 失败", app.Editor.ErrorText);
            Assert.Contains(app.All(), e => HasClass(e, "td-conn-dialog__error") && e.TextContent.Contains("解析连接 URL 失败", StringComparison.Ordinal));
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Mysql_tls_fields_validate_and_save()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            EnterConfig(app, "mysql");
            app.Click(ConfigTabButton(app, "TLS/SSL"));
            Assert.Equal("tls", app.Editor.ConfigTab);

            // 打开 TLS 模式下拉并选择“验证 CA”。
            app.Click(app.All().First(e => HasClass(e, "td-settings__select") && e.TextContent.Contains("优先使用", StringComparison.Ordinal)));
            Assert.Contains(app.All(), e => HasClass(e, "td-settings__options"));
            app.Click(TextNode(app, "验证 CA"));
            Assert.Equal("verify_ca", app.Editor.MysqlTlsMode);
            Assert.Contains(app.All(), e => HasClass(e, "td-settings__select") && e.TextContent.Contains("验证 CA", StringComparison.Ordinal));

            // mTLS：只填客户端证书不填私钥 → 保存被拦截并给出错误。
            app.Editor.Database = "app";
            app.Editor.CaCertPath = "/etc/certs/ca.pem";
            app.Editor.ClientCertPath = "/etc/certs/client.crt";
            app.Platform.RunFrame();
            app.Click(TextNode(app, "保存"));
            Assert.True(app.Editor.IsOpen);
            Assert.Contains("客户端证书和私钥必须一起填写", app.Editor.ErrorText);
            Assert.Contains(app.All(), e => HasClass(e, "td-conn-dialog__error") && e.TextContent.Contains("客户端证书和私钥必须一起填写", StringComparison.Ordinal));

            // 补上私钥后保存成功，SSL 配置写入完整。
            app.Editor.ClientKeyPath = "/etc/certs/client.key";
            app.Platform.RunFrame();
            app.Click(TextNode(app, "保存"));
            Assert.False(app.Editor.IsOpen);
            Assert.Equal(1, app.Connections.ConfigCount);
            ConnectionConfig saved = app.Connections.Configs[0];
            Assert.Equal(SslMode.VerifyCa, saved.Ssl?.Mode);
            Assert.Equal("/etc/certs/ca.pem", saved.CaCertPath);
            Assert.Equal("/etc/certs/client.crt", saved.ClientCertPath);
            Assert.Equal("/etc/certs/client.key", saved.ClientKeyPath);
            Assert.Equal("app", saved.Database);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Postgres_tls_mode_maps_and_legacy_flag_goes_to_url_params()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            EnterConfig(app, "postgres");
            app.Editor.Database = "shop";
            app.Editor.UrlParams = "application_name=dbdeck";
            app.Click(ConfigTabButton(app, "TLS/SSL"));

            // 默认禁用；选“完整验证”。
            app.Click(app.All().First(e => HasClass(e, "td-settings__select") && e.TextContent.Contains("禁用", StringComparison.Ordinal)));
            app.Click(TextNode(app, "完整验证"));
            Assert.Equal("verify-full", app.Editor.PostgresTlsMode);
            // 开启旧版 TLS 兼容。
            app.Click(app.All().First(e => HasClass(e, "td-checkbox") && e.TextContent.Contains("关闭", StringComparison.Ordinal)));
            Assert.True(app.Editor.PostgresLegacyTls);
            app.Platform.RunFrame();
            app.Click(TextNode(app, "保存"));
            Assert.False(app.Editor.IsOpen);

            ConnectionConfig saved = app.Connections.Configs[0];
            Assert.Equal(SslMode.VerifyIdentity, saved.Ssl?.Mode);
            Assert.Equal("application_name=dbdeck&dbx_legacy_tls=true", saved.UrlParams);

            // 编辑时回填：配置步直接打开，TLS 模式与旧版兼容状态还原。
            app.Editor.OpenEdit(saved);
            app.Platform.RunFrame();
            Assert.Equal("config", app.Editor.DialogStep);
            Assert.Equal("verify-full", app.Editor.PostgresTlsMode);
            Assert.True(app.Editor.PostgresLegacyTls);
            Assert.Equal(SslMode.VerifyIdentity, app.Editor.TryBuild(out _)?.Ssl?.Mode);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Redis_tls_toggle_and_insecure_flag_save_and_reload()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            EnterConfig(app, "redis");
            app.Editor.Database = "2";
            app.Click(ConfigTabButton(app, "TLS/SSL"));
            app.Click(app.All().First(e => HasClass(e, "td-checkbox") && e.TextContent.Contains("启用加密连接", StringComparison.Ordinal)));
            Assert.True(app.Editor.TlsEnabled);
            app.Click(app.All().First(e => HasClass(e, "td-checkbox") && e.TextContent.Trim() == "☐ 关闭"));
            Assert.True(app.Editor.RedisTlsInsecure);
            Assert.Contains(app.All(), e => HasClass(e, "td-checkbox") && e.TextContent.Trim() == "☑ 开启");

            // 只填客户端证书 → Redis 的 mTLS 成对校验。
            app.Editor.ClientCertPath = "/certs/client.crt";
            Assert.Null(app.Editor.TryBuild(out string? err));
            Assert.Contains("Redis TLS 客户端证书和私钥必须同时配置", err);
            app.Editor.ClientCertPath = "";
            app.Editor.RedisTlsInsecure = true;
            app.Platform.RunFrame();
            app.Click(TextNode(app, "保存"));
            Assert.False(app.Editor.IsOpen);
            ConnectionConfig saved = app.Connections.Configs[0];
            Assert.Equal(SslMode.Require, saved.Ssl?.Mode);
            Assert.Equal("insecure=true", saved.UrlParams);
            Assert.Equal("2", saved.Database);

            app.Editor.OpenEdit(saved);
            app.Platform.RunFrame();
            Assert.True(app.Editor.TlsEnabled);
            Assert.Equal("config", app.Editor.DialogStep);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Ssh_layer_fields_validate_and_persist()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            EnterConfig(app, "mysql");
            app.Click(ConfigTabButton(app, "隧道/代理"));
            Assert.Contains(app.All(), e => e.TextContent.Contains("本次为直连", StringComparison.Ordinal));

            // 添加 SSH 层后主机为空 → 校验拦截。
            app.Click(app.All().First(e => e.HasClass("td-chip-btn") && e.TextContent.Trim() == "添加 SSH 层"));
            Assert.True(app.Editor.SshEnabled);
            app.Editor.Database = "";
            app.Platform.RunFrame();
            app.Click(TextNode(app, "保存"));
            Assert.True(app.Editor.IsOpen);
            Assert.Equal("第 1 层：SSH 主机不能为空", app.Editor.ErrorText);

            // 填主机、非法端口 → 端口校验。
            app.Editor.SshHost = "bastion.example.com";
            app.Editor.SshPortText = "70000";
            Assert.Null(app.Editor.TryBuild(out string? portErr));
            Assert.Contains("SSH 端口必须在 1 到 65535 之间", portErr);

            // 填用户名、切换到私钥认证并填写路径/密码短语、固定本地端口。
            app.Editor.SshPortText = "2222";
            app.Editor.SshUsername = "ops";
            app.Click(app.All().First(e => HasClass(e, "td-settings__select") && e.TextContent.Trim() == "密码▾"));
            app.Click(TextNode(app, "私钥"));
            Assert.Equal("key", app.Editor.SshAuthMethod);
            app.Editor.SshPrivateKeyPath = "~/.ssh/id_ed25519";
            app.Editor.SshPassphrase = "pp";
            app.Editor.SshLocalPortText = "15432";
            app.Platform.RunFrame();
            Assert.Contains(app.All(), e => e.TextContent.Contains("密钥路径", StringComparison.Ordinal));

            app.Click(TextNode(app, "保存"));
            Assert.False(app.Editor.IsOpen);
            ConnectionConfig saved = app.Connections.Configs[0];
            Assert.NotNull(saved.Ssh);
            Assert.Equal("bastion.example.com", saved.Ssh!.Host);
            Assert.Equal(2222, saved.Ssh.Port);
            Assert.Equal("ops", saved.Ssh.Username);
            Assert.Equal("private_key", saved.Ssh.AuthMethod);
            Assert.Equal("~/.ssh/id_ed25519", saved.Ssh.PrivateKeyPath);
            Assert.Equal("pp", saved.Ssh.Passphrase);
            Assert.Equal(15432, saved.Ssh.LocalPort);
            Assert.Single(saved.TransportLayers);
            Assert.Equal("ssh", saved.TransportLayers[0].Kind);
            Assert.True(saved.TransportLayers[0].Enabled);
            SshTunnelConfig layerSsh = saved.TransportLayers[0].Ssh!;
            Assert.Equal("bastion.example.com", layerSsh.Host);
            Assert.Equal(2222, layerSsh.Port);
            Assert.Equal("ops", layerSsh.Username);
            Assert.Equal("private_key", layerSsh.AuthMethod);
            Assert.Equal("~/.ssh/id_ed25519", layerSsh.PrivateKeyPath);
            Assert.Equal("pp", layerSsh.Passphrase);
            Assert.Equal(15432, layerSsh.LocalPort);

            // 编辑回填：SSH 开关、字段和认证方式还原。
            app.Editor.OpenEdit(saved);
            app.Platform.RunFrame();
            Assert.True(app.Editor.SshEnabled);
            Assert.Equal("bastion.example.com", app.Editor.SshHost);
            Assert.Equal("2222", app.Editor.SshPortText);
            Assert.Equal("ops", app.Editor.SshUsername);
            // 带回填了密码短语，认证方式还原为“私钥 + 密码短语”。
            Assert.Equal("key+password", app.Editor.SshAuthMethod);
            Assert.Equal("~/.ssh/id_ed25519", app.Editor.SshPrivateKeyPath);
            Assert.Equal("15432", app.Editor.SshLocalPortText);

            // 移除 SSH 层后保存会清空隧道。
            app.Editor.SshEnabled = false;
            ConnectionConfig cleared = app.Editor.TryBuild(out _)!;
            Assert.Null(cleared.Ssh);
            Assert.Empty(cleared.TransportLayers);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Advanced_fields_color_note_and_sqlite_options_persist()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            EnterConfig(app, "sqlite");
            string path = TempDbPath();
            app.Editor.Database = path;
            app.Editor.Name = "本地库";
            app.Editor.Username = "ignored";
            // 连接信息页：颜色圆点 + 备注与“显示”勾选 + 加密密码 + 扩展库。
            app.Click(ColorButton(app, "蓝色"));
            Assert.Equal("#3b82f6", app.Editor.Color);
            app.Editor.Note = "测试备注";
            app.Platform.RunFrame();
            ClickInDialogContent(app, app.All().First(e => HasClass(e, "td-checkbox") && e.TextContent.Trim() == "☐ 显示"));
            Assert.True(app.Editor.ShowNote);
            app.Editor.SqliteCipherKey = "cipher-secret";
            app.Editor.SqliteExtensions = "/opt/ext/spatialite.so|sqlite3_spatialite_init";
            // 勾选“保存密码”才会把加密密码加密落盘。
            ClickInDialogContent(app, app.All().First(e => HasClass(e, "td-checkbox") && e.TextContent.Contains("保存密码", StringComparison.Ordinal)));
            Assert.True(app.Editor.SavePassword);

            // 高级页：超时、默认 Schema、初始化脚本、系统 Schema/库。
            app.Click(ConfigTabButton(app, "高级"));
            app.Editor.ConnectTimeoutSecs = 30;
            app.Editor.QueryTimeoutSecs = 120;
            app.Editor.WriteTimeoutSecs = 60;
            app.Editor.IdleTimeoutSecs = 300;
            app.Editor.IdleDisconnectSecs = 600;
            app.Editor.KeepaliveIntervalSecs = 45;
            app.Editor.DefaultSchema = "main";
            app.Editor.InitScript = "PRAGMA journal_mode=WAL;";
            app.Editor.ShowSystemSchemas = true;
            app.Editor.ShowSystemDatabases = true;
            app.Platform.RunFrame();
            app.Click(TextNode(app, "保存"));
            Assert.False(app.Editor.IsOpen);

            ConnectionConfig saved = app.Connections.Configs[0];
            Assert.Equal("#3b82f6", saved.Color);
            Assert.Equal("测试备注", saved.Note);
            Assert.Equal("true", saved.Options["showNote"]);
            Assert.Equal("/opt/ext/spatialite.so|sqlite3_spatialite_init", saved.Options["sqliteExtensions"]);
            Assert.True(saved.Options.ContainsKey("sqliteCipherKeyEnc"));
            Assert.False(saved.Options.ContainsKey("sqliteCipherKey"));
            Assert.NotEqual("cipher-secret", saved.Options["sqliteCipherKeyEnc"]);
            Assert.False(saved.Options.ContainsKey("sqliteCipherKeyRuntimeOnly"));
            Assert.Equal(30, saved.ConnectTimeoutSecs);
            Assert.Equal(120, saved.QueryTimeoutSecs);
            Assert.Equal(60, saved.WriteTimeoutSecs);
            Assert.Equal(300, saved.IdleTimeoutSecs);
            Assert.Equal(600, saved.IdleDisconnectSecs);
            Assert.Equal(45, saved.KeepaliveIntervalSecs);
            Assert.Equal("main", saved.DefaultSchema);
            Assert.Equal("PRAGMA journal_mode=WAL;", saved.InitScript);
            Assert.True(saved.ShowSystemSchemas);
            Assert.True(saved.ShowSystemDatabases);

            // 编辑回填：加密密码解密后回到输入框，扩展库/颜色/备注/显示开关还原。
            app.Editor.OpenEdit(saved);
            app.Platform.RunFrame();
            Assert.Equal("cipher-secret", app.Editor.SqliteCipherKey);
            Assert.Equal("/opt/ext/spatialite.so|sqlite3_spatialite_init", app.Editor.SqliteExtensions);
            Assert.Equal("#3b82f6", app.Editor.Color);
            Assert.True(app.Editor.ShowNote);
            Assert.Equal(30, app.Editor.ConnectTimeoutSecs);
            Assert.Equal("main", app.Editor.DefaultSchema);
            Assert.True(app.Editor.ShowSystemSchemas);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    static Element ColorButton(HeadlessApp app, string title) =>
        app.All().First(e => HasClass(e, "td-conn-color") && e.GetAttribute("title") == title);

    [Fact]
    public void Sqlite_cipher_key_without_save_password_is_not_persisted_in_plain_text()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            EnterConfig(app, "sqlite");
            app.Editor.Database = TempDbPath();
            app.Editor.SqliteCipherKey = "runtime-only-key";
            Assert.False(app.Editor.SavePassword);
            ConnectionConfig built = app.Editor.TryBuild(out _)!;
            Assert.False(built.Options.ContainsKey("sqliteCipherKeyEnc"));
            Assert.False(built.Options.ContainsKey("sqliteCipherKey"));
            Assert.Equal("true", built.Options["sqliteCipherKeyRuntimeOnly"]);

            // 编辑未勾选“保存密码”的新连接再保存：不落盘，仍为仅运行期。
            app.Editor.OpenEdit(built);
            Assert.Equal("", app.Editor.SqliteCipherKey);
            Assert.Equal("true", app.Editor.TryBuild(out _)!.Options["sqliteCipherKeyRuntimeOnly"]);

            // 勾选“保存密码”后改为加密落盘；再次编辑回填明文；随后取消勾选且未改动则保留原密文。
            app.Editor.OpenEdit(built);
            app.Editor.SqliteCipherKey = "persisted-key";
            app.Editor.SavePassword = true;
            ConnectionConfig first = app.Editor.TryBuild(out _)!;
            Assert.True(first.Options.ContainsKey("sqliteCipherKeyEnc"));
            app.Editor.OpenEdit(first);
            app.Platform.RunFrame();
            Assert.Equal("persisted-key", app.Editor.SqliteCipherKey);
            app.Editor.SavePassword = false;
            ConnectionConfig second = app.Editor.TryBuild(out _)!;
            Assert.Equal(first.Options["sqliteCipherKeyEnc"], second.Options["sqliteCipherKeyEnc"]);
            Assert.False(second.Options.ContainsKey("sqliteCipherKeyRuntimeOnly"));

            // 取消勾选且改动了密码 → 旧密文移除，仅运行期保留新值。
            app.Editor.OpenEdit(first);
            app.Editor.SqliteCipherKey = "changed-key";
            app.Editor.SavePassword = false;
            ConnectionConfig third = app.Editor.TryBuild(out _)!;
            Assert.False(third.Options.ContainsKey("sqliteCipherKeyEnc"));
            Assert.False(third.Options.ContainsKey("sqliteCipherKey"));
            Assert.Equal("true", third.Options["sqliteCipherKeyRuntimeOnly"]);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }

    [Fact]
    public void Edit_existing_connection_shows_save_connect_and_cancel_footer()
    {
        UseInMemoryCore();
        try
        {
            using var app = new HeadlessApp();
            OpenNew(app);
            EnterConfig(app, "mysql");
            app.Editor.Host = "10.0.0.5";
            app.Editor.PortText = "3306";
            app.Editor.Database = "demo";
            app.Editor.Username = "u";
            app.Platform.RunFrame();
            Assert.DoesNotContain(app.All(), e => HasClass(e, "td-checkbox") && e.TextContent.Contains("浏览", StringComparison.Ordinal));
            app.Click(TextNode(app, "保存"));
            Assert.False(app.Editor.IsOpen);
            ConnectionConfig saved = app.Connections.Configs[0];
            Assert.Equal("10.0.0.5", saved.Host);
            Assert.Equal(3306, saved.Port);
            Assert.Equal("demo", saved.Database);

            // 编辑已有连接：直接进入配置步，标题为“编辑连接”，页脚不含“上一步”。
            app.Editor.OpenEdit(saved);
            app.Platform.RunFrame();
            Assert.Equal("config", app.Editor.DialogStep);
            Assert.Equal("编辑连接", app.All().First(e => HasClass(e, "q-card__title") && e.Parent != null && HasClass(e.Parent, "td-conn-dialog__head")).TextContent.Trim());
            Assert.DoesNotContain(app.All(), e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == "上一步");
            app.Editor.Name = "改名后";
            app.Editor.Host = "10.0.0.6";
            app.Platform.RunFrame();
            app.Click(TextNode(app, "保存"));
            Assert.False(app.Editor.IsOpen);
            Assert.Equal(1, app.Connections.ConfigCount);
            ConnectionConfig reloaded = app.Connections.Configs[0];
            Assert.Equal(saved.Id, reloaded.Id);
            Assert.Equal("改名后", reloaded.DisplayName);
            Assert.Equal("10.0.0.6", reloaded.Host);
            Assert.Empty(app.UnhandledErrors);
        }
        finally { TearDown(); }
    }
}
