using DbDeck.Core.Models;
using DbDeck.Core.Persistence;
using Xunit;

namespace DbDeck.Core.Tests;

public sealed class PersistenceTests
{
    [Fact]
    public void Secret_codec_roundtrip_and_tamper()
    {
        var codec = new SecretCodec(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        string enc = codec.Encrypt("p@ssword-中文");
        Assert.StartsWith("v1:", enc);
        Assert.DoesNotContain("p@ssword", enc);
        Assert.Equal("p@ssword-中文", codec.Decrypt(enc));
        Assert.Equal("", codec.Encrypt(""));
        Assert.Equal("plain", codec.Decrypt("plain"));
        Assert.NotEqual(enc, codec.Encrypt("p@ssword-中文"));
        char[] chars = enc.ToCharArray();
        chars[^2] = chars[^2] == 'A' ? 'B' : 'A';
        Assert.ThrowsAny<Exception>(() => codec.Decrypt(new string(chars)));
    }

    [Fact]
    public void Connections_persist_with_encrypted_password()
    {
        using StateStore store = StateStore.OpenInMemory();
        var cfg = new ConnectionConfig
        {
            Id = "id-1", Name = "本地", DbType = "sqlite", Database = "C:/a.db", Password = "secret", SavePassword = true,
            Ssh = new SshTunnelConfig { Host = "jump", Port = 2222, Username = "u", RemotePort = 3306 },
            Options = new Dictionary<string, string> { ["charset"] = "utf8mb4" },
        };
        store.SaveConnection(cfg, persistPassword: true);
        store.SaveConnection(new ConnectionConfig { Id = "id-2", Name = "无密码", DbType = "mysql", Host = "h", Port = 3306, Password = "x", SavePassword = false }, persistPassword: false);

        List<ConnectionConfig> loaded = store.LoadConnections();
        Assert.Equal(2, loaded.Count);
        ConnectionConfig first = loaded[0];
        Assert.Equal("本地", first.Name);
        Assert.NotEqual("secret", first.Password);
        Assert.StartsWith("v1:", first.Password);
        Assert.Equal("secret", store.DecryptPassword(first));
        Assert.Equal("jump", first.Ssh!.Host);
        Assert.Equal(2222, first.Ssh.Port);
        Assert.Equal("utf8mb4", first.Options["charset"]);
        Assert.Equal("", loaded[1].Password);

        store.SaveConnection(cfg with { Name = "改名" }, persistPassword: true);
        Assert.Equal("改名", store.LoadConnections()[0].Name);

        store.DeleteConnection("id-1");
        Assert.Single(store.LoadConnections());
    }

    [Fact]
    public void Settings_history_and_saved_sql_roundtrip()
    {
        using StateStore store = StateStore.OpenInMemory();
        Assert.Equal("system", store.LoadSettings().Theme);
        store.SaveSettings(new AppSettings { Theme = "dark", FontSize = 15, SidebarWidth = 320, DefaultPageSize = 50 });
        AppSettings s = store.LoadSettings();
        Assert.Equal("dark", s.Theme);
        Assert.Equal(15, s.FontSize);
        Assert.Equal(320, s.SidebarWidth);

        QueryHistoryItem h1 = store.AddHistory(new QueryHistoryItem { ConnectionId = "c1", Database = "main", Sql = "select 1", Status = "success", ExecutionTimeMs = 1.5, RowCount = 1, ExecutedAt = "2026-01-01T00:00:00Z" });
        QueryHistoryItem h2 = store.AddHistory(new QueryHistoryItem { ConnectionId = "c2", Sql = "select 2", Status = "error", ErrorMessage = "boom", ExecutedAt = "2026-01-01T00:00:01Z" });
        Assert.True(h2.Id > h1.Id);
        List<QueryHistoryItem> all = store.LoadHistory();
        Assert.Equal(2, all.Count);
        Assert.Equal("boom", all[0].ErrorMessage);
        Assert.Single(store.LoadHistory("c1"));
        store.DeleteHistoryItem(h1.Id);
        Assert.Single(store.LoadHistory());
        store.ClearHistory();
        Assert.Empty(store.LoadHistory());

        store.SaveSqlItem(new SavedSqlItem { Id = "s1", Name = "Q1", Folder = "f", Sql = "select 1", CreatedAt = "t", UpdatedAt = "t" });
        store.SaveSqlItem(new SavedSqlItem { Id = "s1", Name = "Q1b", Folder = "f", Sql = "select 2", CreatedAt = "t", UpdatedAt = "t2" });
        SavedSqlItem saved = Assert.Single(store.LoadSavedSql());
        Assert.Equal("Q1b", saved.Name);
        Assert.Equal("select 2", saved.Sql);
        store.DeleteSqlItem("s1");
        Assert.Empty(store.LoadSavedSql());
    }
}
