using System.Globalization;
using System.Text;

namespace DbDeck.Core.Drivers;

/// <summary>SQLite 路径与文件校验辅助（对应 dbx <c>sqlite.rs</c> 的 open_sqlite_handle / attach_database 路径逻辑、<c>path_utils.rs</c> 与 <c>file_validator.rs</c>）。</summary>
internal static class SqlitePaths
{
    private static readonly byte[] SqliteHeader = "SQLite format 3\0"u8.ToArray();

    public static string ExpandTilde(string path)
    {
        if (!path.StartsWith('~')) return path;
        if (path.Length == 1) return CurrentHome() ?? path;
        if (path[1] == '/')
        {
            string? home = CurrentHome();
            return home is not null ? home + path[1..] : path;
        }

        string namedPath = path[1..];
        int slash = namedPath.IndexOf('/');
        string username = slash < 0 ? namedPath : namedPath[..slash];
        string suffix = slash < 0 ? "" : namedPath[slash..];
        string? namedHome = NamedUserHome(username);
        return namedHome is not null ? namedHome + suffix : path;
    }

    private static string? CurrentHome()
    {
        string? home = Environment.GetEnvironmentVariable("HOME");
        if (home is not null) return home;
        return Environment.GetEnvironmentVariable("USERPROFILE");
    }

    private static string? NamedUserHome(string username)
    {
        // 参考实现仅在 Unix 上通过 getpwnam 解析 `~user`；Windows 恒不展开，
        // Unix 上也无法在 AOT 友好的托管代码中查询 passwd，按未解析保留原样。
        _ = username;
        return null;
    }

    public static bool IsMemoryDatabasePath(string path) =>
        path.Trim().Equals(":memory:", StringComparison.OrdinalIgnoreCase);

    public static bool IsNetworkPath(string path)
    {
        string normalized = path.Replace('/', '\\');
        bool isVerbatimUnc = normalized.Length >= 8 && normalized[..8].Equals("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase);
        return isVerbatimUnc
            || (normalized.StartsWith("\\\\", StringComparison.Ordinal) && !normalized.StartsWith("\\\\?\\", StringComparison.Ordinal))
            || normalized.Contains("wsl.localhost", StringComparison.Ordinal)
            || normalized.Contains("wsl$", StringComparison.Ordinal);
    }

    public static string RestorePlainUncPath(string path)
    {
        bool isVerbatimUnc = path.Length >= 8 && path[..8].Replace('/', '\\').Equals("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase);
        if (!isVerbatimUnc) return path;
        return "\\\\" + path[8..].Replace('/', '\\');
    }

    public static string NetworkPathUri(string path)
    {
        string restored = RestorePlainUncPath(path);
        int hash = restored.IndexOf('#');
        string pathAndQuery = hash < 0 ? restored : restored[..hash];
        string? fragment = hash < 0 ? null : restored[(hash + 1)..];
        int q = pathAndQuery.IndexOf('?');
        string filePath = q < 0 ? pathAndQuery : pathAndQuery[..q];
        string query = q < 0 ? "" : pathAndQuery[(q + 1)..];
        if (!UriQueryHasParam(query, "nolock"))
        {
            if (query.Length > 0) query += "&";
            query += "nolock=1";
        }
        var sb = new StringBuilder("file:").Append(filePath);
        if (query.Length > 0) sb.Append('?').Append(query);
        if (fragment is not null) sb.Append('#').Append(fragment);
        return sb.ToString();
    }

    public static bool UriQueryHasParam(string query, string name)
    {
        foreach (string part in query.Split('&'))
        {
            int eq = part.IndexOf('=');
            string key = eq < 0 ? part : part[..eq];
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static bool PathHasSqliteHeader(string path)
    {
        FileStream file;
        try
        {
            file = File.OpenRead(path);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"failed to open file: {ex.Message}", ex);
        }
        using (file)
        {
            byte[] header = new byte[16];
            int read = 0;
            try
            {
                while (read < header.Length)
                {
                    int n = file.Read(header, read, header.Length - read);
                    if (n <= 0) return false;
                    read += n;
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"failed to read file header: {ex.Message}", ex);
            }
            return header.AsSpan().SequenceEqual(SqliteHeader);
        }
    }

    public static void ValidateExistingSqliteFile(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        long length;
        try
        {
            length = Directory.Exists(path) ? 1 : new FileInfo(path).Length;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"failed to inspect SQLite database file: {ex.Message}", ex);
        }
        if (length == 0) return;
        if (PathHasSqliteHeader(path)) return;
        throw new InvalidOperationException("Selected file is not a valid SQLite database file.");
    }

    /// <summary>对应 <c>file_validator.rs::validate_file_path</c>。</summary>
    public static void ValidateFilePath(string path, Func<string, bool> isNetworkPath)
    {
        if (path.Length == 0) throw new InvalidOperationException("File path cannot be empty");
        if (path.Contains('\0')) throw new InvalidOperationException("File path contains null characters");
        string expanded = ExpandTilde(path);
        if (!isNetworkPath(path))
        {
            if (!File.Exists(expanded) && !Directory.Exists(expanded))
                throw new InvalidOperationException($"File does not exist: {path}");
            if (Directory.Exists(expanded))
                throw new InvalidOperationException($"File path is a directory, not a file: {path}");
            if (!File.Exists(expanded))
                throw new InvalidOperationException($"File path is not a valid file: {path}");
        }
    }

    public static void EnsureParentDir(string path)
    {
        string? parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
    }

    /// <summary>
    /// 决定 DbDeck 下 <c>create_if_missing</c> 的语义：参考 dbx 对普通连接使用 <c>create_if_missing=false</c>，
    /// 但 DbDeck 既有测试（连接不存在文件即创建）依赖自动创建；仅在显式 <c>mode=ro</c> 时保持严格只读。
    /// </summary>
    public static bool ShouldCreateIfMissing(string? databasePath)
    {
        if (string.IsNullOrEmpty(databasePath)) return true;
        int q = databasePath.IndexOf('?');
        if (q < 0) return true;
        string query = ExtractUriQuery(databasePath);
        foreach (string part in query.Split('&'))
        {
            int eq = part.IndexOf('=');
            if (eq < 0) continue;
            string key = part[..eq];
            string value = part[(eq + 1)..];
            if (key.Equals("mode", StringComparison.OrdinalIgnoreCase) && value.Equals("ro", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    public static string ExtractUriQuery(string path)
    {
        int q = path.IndexOf('?');
        if (q < 0) return "";
        int hash = path.IndexOf('#', q);
        return hash < 0 ? path[(q + 1)..] : path[(q + 1)..hash];
    }

    /// <summary>宽松百分号解码（对应 <c>percent_decode_str(...).decode_utf8_lossy()</c>）。</summary>
    public static string DecodeUrlParam(string value)
    {
        string replaced = value.Replace('+', ' ');
        var bytes = new List<byte>(replaced.Length);
        int i = 0;
        while (i < replaced.Length)
        {
            char c = replaced[i];
            if (c == '%' && i + 2 < replaced.Length && IsHex(replaced[i + 1]) && IsHex(replaced[i + 2]))
            {
                bytes.Add((byte)((HexValue(replaced[i + 1]) << 4) | HexValue(replaced[i + 2])));
                i += 3;
                continue;
            }
            if (c < 0x80)
            {
                bytes.Add((byte)c);
                i++;
                continue;
            }
            // 按 UTF-8 字节序列复制（代理对合并）。
            int len = char.IsHighSurrogate(c) && i + 1 < replaced.Length && char.IsLowSurrogate(replaced[i + 1]) ? 2 : 1;
            bytes.AddRange(Encoding.UTF8.GetBytes(replaced.Substring(i, len)));
            i += len;
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static bool IsHex(char c) => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    private static int HexValue(char c) =>
        c <= '9' ? c - '0' : (c <= 'F' ? c - 'A' + 10 : c - 'a' + 10);

    internal static string AsciiLower(string value)
    {
        if (!value.Any(static c => c is >= 'A' and <= 'Z')) return value;
        var chars = value.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (chars[i] is >= 'A' and <= 'Z') chars[i] = (char)(chars[i] + 32);
        return new string(chars);
    }

    internal static string AsciiUpper(string value)
    {
        if (!value.Any(static c => c is >= 'a' and <= 'z')) return value;
        var chars = value.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (chars[i] is >= 'a' and <= 'z') chars[i] = (char)(chars[i] - 32);
        return new string(chars);
    }

    internal static string Invariant(long value) => value.ToString(CultureInfo.InvariantCulture);
}
