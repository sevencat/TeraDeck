using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.Themes.Fluent;
using AwAUI.UI;
using DbDeck.App.Services;
using DbDeck.Core.Services;

AppServices.CoreFactory = () => CoreHost.CreateInMemory();
var platform = new HeadlessPlatform { DefaultScale = 1 };
Reactive.DefaultDispatcher = platform.Dispatcher;
var window = (HeadlessWindow)platform.CreateWindow(new WindowOptions { Title = "DbDeck", Size = new Size(1024, 640) });
var renderer = new SoftwareRenderBackend();
var lifetime = new SingleViewApplicationLifetime(window, platform, renderer, TE()) { HostConfiguring = host => host.UseFluentTheme() };
var session = lifetime.Attach(new HostedApp(), []);
platform.RunFrame();

static void Walk(Element e, List<Element> list)
{
    list.Add(e);
    for (Element? c = e.FirstChild; c != null; c = c.NextSibling) Walk(c, list);
}
var Dfs = () => { var l = new List<Element>(); Walk(lifetime.Host!.Root.RootElement, l); return l; };
static string Cls(Element e) => e.ClassName;
static bool HasClass(Element e, string cls) => Cls(e).Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls);
static List<Element> Siblings(Element first)
{
    var list = new List<Element>();
    for (Element? e = first; e != null; e = e.NextSibling) list.Add(e);
    return list;
}
void Click(Element t)
{
    var c = t.BoundingRect.Center;
    window.SendPointer(new RawPointerEvent(RawPointerEventType.Move, PointerType.Mouse, 1, c, PointerButtons.None, PointerButtons.None, KeyModifiers.None, TimeSpan.Zero));
    window.SendPointer(new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, c, PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.Zero));
    window.SendPointer(new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, c, PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.Zero));
    platform.RunFrame();
}
(Element Item, Element Star) Find(string itemClass, string wrapperClass, string label)
{
    var all = Dfs();
    var wrapper = all.First(e => HasClass(e, wrapperClass));
    foreach (var wrap in Siblings(wrapper.FirstChild!))
    {
        Element? item = null, star = null;
        for (Element? c = wrap.FirstChild; c != null; c = c.NextSibling)
        {
            if (HasClass(c, itemClass)) item = c;
            else if (HasClass(c, "td-picker__star")) star = c;
        }
        if (item != null && star != null && item.TextContent.Contains(label, StringComparison.Ordinal)) return (item, star);
    }
    throw new Exception("not found " + label);
}
Element TextNode(string text) => Dfs().First(e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() == text);
var ed = AppServices.Editor;
Console.WriteLine("initial DbType=" + ed.DbType + " view=" + ed.PickerView + " fav=" + string.Join(",", ed.FavoriteDbTypes));
Click(Dfs().First(e => HasClass(e, "td-toolbar-btn") && e.TextContent.Contains("新建连接", StringComparison.Ordinal)));
Console.WriteLine("after open DbType=" + ed.DbType + " view=" + ed.PickerView);
Click(TextNode("☰"));
Console.WriteLine("after list click view=" + ed.PickerView);
var (pgRow, rowStar) = Find("td-picker__row", "td-picker__list", "PostgreSQL");
Console.WriteLine("row star " + rowStar.BoundingRect + " row " + pgRow.BoundingRect);
Click(rowStar);
Console.WriteLine("after rowStar fav=" + string.Join(",", ed.FavoriteDbTypes));
{
    var mod = lifetime.GetType().Assembly.GetTypes().FirstOrDefault(t => t.GetField("__hs66", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public) != null);
    Console.Error.WriteLine("host type=" + lifetime.GetType().FullName + " gen type=" + mod?.FullName + " iface " + string.Join(",", lifetime.GetType().GetInterfaces().Select(i => i.Name)));
    if (mod != null) foreach (var f in mod.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
        if (f.Name.StartsWith("__hs6") || f.Name.StartsWith("__hr6")) {
            object? owner = f.DeclaringType!.IsInstanceOfType(lifetime) ? lifetime : null;
            if (owner == null) foreach (var fld in lifetime.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)) { var v = fld.GetValue(lifetime); if (v != null && f.DeclaringType.IsInstanceOfType(v)) { owner = v; break; } }
            var val = owner == null ? null : f.GetValue(owner);
            Console.Error.WriteLine("  field " + f.DeclaringType!.Name + "." + f.Name + " = " + (val == null ? "null" : val is Delegate d ? d.Method.Name + "#" + d.GetHashCode() : val.ToString()));
        }
}
Dump("after rowStar");
Console.Error.WriteLine("ROW direct: row=" + pgRow.GetHashCode() + " rowNext=" + (pgRow.NextSibling as Element)?.GetHashCode() + " rowPrev=" + (rowStar.PreviousSibling as Element)?.GetHashCode() + " starFound=" + rowStar.GetHashCode() + " rowChildren=" + string.Join(",", pgRow.Children.Select(c => c.GetType().Name + ":" + c.GetHashCode())));
Console.Error.WriteLine("ROW texts: row.Text=" + pgRow.TextContent.Replace("\n","|") + " star.Text=" + rowStar.TextContent + " footer=" + string.Join(" | ", Dfs().Where(e => e.GetType().Name == "TextNodeElement").Select(e => e.TextContent.Trim()).Where(t => t.StartsWith("已选择") || t == "PostgreSQL")));
Click(TextNode("▦"));
Console.WriteLine("after icon click view=" + ed.PickerView);
Dump("after icon click");
var (mysqlTile, tileStar) = Find("td-picker__tile", "td-picker__grid", "MySQL");
Console.WriteLine("tileStar " + tileStar.BoundingRect + " tile " + mysqlTile.BoundingRect);
Click(tileStar);
Console.WriteLine("after tileStar fav=" + string.Join(",", ed.FavoriteDbTypes));
Dump("after tileStar");
var (pgTile, pgStar) = Find("td-picker__tile", "td-picker__grid", "PostgreSQL");
Console.WriteLine("pgStar " + pgStar.BoundingRect + " pgTile " + pgTile.BoundingRect + " pgClass=[" + pgStar.ClassName + "]");
{
    var rootProp = lifetime.Host!.GetType().GetProperty("Root", System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Public);
    Console.Error.WriteLine("host root prop=" + (rootProp?.GetValue(lifetime.Host)?.GetType().Name ?? "null"));
    Console.Out.Flush();
    var r = rootProp?.GetValue(lifetime.Host);
    var imv = r?.GetType().GetProperty("Input", System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Public)?.GetValue(r);
    Console.Error.WriteLine("imv=" + (imv?.GetType().Name ?? "null"));
    if (imv != null)
    {
        var rootObj = imv.GetType().GetField("_root", System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(imv)!;
        var pl = rootObj.GetType().GetMethod("get_Pipeline")?.Invoke(rootObj, null);
        if (pl != null)
        {
            Console.Error.WriteLine("  pipeline fields: " + string.Join(", ", pl.GetType().GetFields(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Public).Select(f => f.Name + ":" + f.FieldType.Name)));
            Console.Error.WriteLine("  pipeline methods: " + string.Join(", ", pl.GetType().GetMethods(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.DeclaredOnly).Select(f => f.Name)));
        }
        Console.Error.WriteLine("  input fields: " + string.Join(", ", imv.GetType().GetFields(System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Public).Where(f=>f.Name.Contains("Hit")||f.Name.Contains("hit")).Select(f => f.Name + ":" + f.FieldType.Name)));
        var pt = (System.Collections.IDictionary)imv.GetType().GetField("_pressTargets", System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(imv)!;
        void Show(string tag)
        {
            Console.Error.WriteLine(tag + " pressTargets=" + pt.Count);
            foreach (System.Collections.DictionaryEntry kv in pt)
            {
                var e = (Element)kv.Value!;
                Console.Error.WriteLine("   ptr=" + kv.Key + " el=" + e.GetHashCode() + " type=" + e.GetType().Name + " cls=[" + e.ClassName + "] rect=" + e.BoundingRect + " txt=" + e.TextContent.Trim() + " attached=" + e.IsAttached);
            }
            var hov = imv.GetType().GetField("_hover", System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(imv) as Element;
            Console.Error.WriteLine("   hover=" + (hov == null ? "null" : hov.GetHashCode() + " " + hov.GetType().Name + " [" + hov.ClassName + "] " + hov.BoundingRect));
            Console.Error.WriteLine("   pgStar=" + pgStar.GetHashCode() + " tileStar=" + tileStar.GetHashCode() + " pgTile=" + pgTile.GetHashCode() + " pgStarAttached=" + pgStar.IsAttached + " pgStarRect=" + pgStar.BoundingRect + " rootSame=" + ReferenceEquals(pgStar.Root, lifetime.Host!.Root));
        }
        Show("before");
        var c = pgStar.BoundingRect.Center;
        window.SendPointer(new RawPointerEvent(RawPointerEventType.Move, PointerType.Mouse, 1, c, PointerButtons.None, PointerButtons.None, KeyModifiers.None, TimeSpan.Zero));
        window.SendPointer(new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, c, PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.Zero));
        Show("afterDown");
        window.SendPointer(new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, c, PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.Zero));
        platform.RunFrame();
        Console.WriteLine("after pgStar fav=" + string.Join(",", ed.FavoriteDbTypes));
    }
}
Console.WriteLine("after pgStar fav=" + string.Join(",", ed.FavoriteDbTypes));
void Dump(string tag)
{
    Console.Error.WriteLine("DUMP " + tag + " view=" + ed.PickerView + " fav=" + string.Join(",", ed.FavoriteDbTypes) + " DbType=" + ed.DbType);
    foreach (var st in Dfs().Where(e => HasClass(e, "td-picker__star")))
        Console.Error.WriteLine("  star " + st.GetHashCode() + " p=" + st.Parent?.GetHashCode() + " [" + st.ClassName + "] " + st.BoundingRect + " txt=" + st.TextContent.Trim() + " pcls=[" + st.Parent?.ClassName + "] ppos=" + st.Parent?.BoundingRect + " ptxt=" + (st.Parent?.TextContent ?? "").Replace("\n", "|"));
    foreach (var l in Dfs().Where(e => e.GetType().Name == "TextNodeElement" && e.TextContent.Trim() is "MySQL" or "PostgreSQL"))
    {
        var bp = l.Parent?.Parent;
        Console.Error.WriteLine("  label " + l.TextContent.Trim() + " p=[" + l.Parent?.ClassName + "] " + l.Parent?.BoundingRect + " gp=" + bp?.GetHashCode() + " [" + bp?.ClassName + "] " + bp?.BoundingRect + " ggp=" + bp?.Parent?.GetHashCode() + " [" + bp?.Parent?.ClassName + "]");
    }
}
Dump("end");
session.Dispose();

static TextEngine TE() { var c = new FontCollection(); string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts"); foreach (string n in new[] { "segoeui.ttf", "seguisym.ttf", "msyh.ttc", "simsun.ttc", "arialuni.ttf", "consola.ttf", "cascadia.ttf" }) { string f = Path.Combine(dir, n); if (File.Exists(f)) c.Register(File.ReadAllBytes(f)); } foreach (string fam in new[] { "sans-serif", "system-ui", "ui-sans-serif", "Roboto", "Segoe UI" }) c.SetGenericFamily(fam, "Segoe UI"); c.SetGenericFamily("monospace", "Consolas"); return new DefaultTextEngine(c); }
sealed class HostedApp : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        AppServices.Initialize();
        if (Lifetime is SingleViewApplicationLifetime s) s.MainView = new DbDeck.App.App();
    }
    public override void OnExit(int exitCode) { AppServices.Shutdown(); base.OnExit(exitCode); }
}
