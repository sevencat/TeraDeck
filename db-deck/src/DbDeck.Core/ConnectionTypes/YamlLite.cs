namespace DbDeck.Core.ConnectionTypes;

/// <summary>
/// 极简 YAML 子集解析器：只支持 dbx 连接类型描述符用到的结构（标量、布尔、整数、列表、单层嵌套映射）。
/// 避免引入完整 YAML 库，兼容 AOT 且零依赖。
/// </summary>
internal static class YamlLite
{
    public static Dictionary<string, object?> Parse(string text)
    {
        var root = new Dictionary<string, object?>(StringComparer.Ordinal);
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int index = 0;
        ParseBlock(lines, 0, lines.Length, ref index, root, 0);
        return root;
    }

    static int IndentOf(string line, out string content)
    {
        int i = 0;
        while (i < line.Length && line[i] == ' ') i++;
        content = line[i..];
        return i;
    }

    static void ParseBlock(string[] lines, int start, int end, ref int index, Dictionary<string, object?> target, int baseIndent)
    {
        index = start;
        while (index < end)
        {
            string raw = lines[index];
            string trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                index++;
                continue;
            }
            int indent = IndentOf(raw, out string content);
            if (indent < baseIndent) return;
            if (indent > baseIndent)
            {
                // 意外的缩进：跳过该行
                index++;
                continue;
            }
            if (content.StartsWith("- ", StringComparison.Ordinal) || content == "-")
            {
                index++;
                continue;
            }
            int colon = FindKeySeparator(content);
            if (colon < 0)
            {
                index++;
                continue;
            }
            string key = Unquote(content[..colon].Trim());
            string rest = content[(colon + 1)..].Trim();
            index++;
            if (rest.Length > 0)
            {
                target[key] = ParseScalarOrFlow(rest);
                continue;
            }
            // 查看下一行决定是映射还是列表
            int next = NextMeaningful(lines, index, end);
            if (next >= end) { target[key] = null; continue; }
            int nextIndent = IndentOf(lines[next], out string nextContent);
            if (nextIndent <= baseIndent)
            {
                target[key] = null;
                continue;
            }
            if (nextContent.StartsWith("- ", StringComparison.Ordinal) || nextContent == "-")
            {
                var list = new List<object?>();
                ParseList(lines, end, ref index, list, nextIndent);
                target[key] = list;
            }
            else
            {
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                ParseBlock(lines, next, end, ref index, map, nextIndent);
                target[key] = map;
            }
        }
    }

    static void ParseList(string[] lines, int end, ref int index, List<object?> list, int itemIndent)
    {
        while (index < end)
        {
            string raw = lines[index];
            string trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                index++;
                continue;
            }
            int indent = IndentOf(raw, out string content);
            if (indent < itemIndent || !(content.StartsWith("- ", StringComparison.Ordinal) || content == "-")) return;
            if (indent > itemIndent) { index++; continue; }
            string item = content.Length > 2 ? content[2..].Trim() : "";
            index++;
            if (item.Length == 0) { list.Add(null); continue; }
            int colon = FindKeySeparator(item);
            if (colon > 0 && !item.StartsWith('"') && !item.StartsWith('\''))
            {
                // 列表项为映射（如 managedDrivers 的 - key: xxx）
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                string k = Unquote(item[..colon].Trim());
                string v = item[(colon + 1)..].Trim();
                map[k] = v.Length > 0 ? ParseScalarOrFlow(v) : null;
                // 读取同列表项的后续键（缩进 > itemIndent）
                int childIndent = NextMeaningfulIndex(lines, index, end, out int ci);
                if (childIndent < end && ci > itemIndent)
                    ParseBlock(lines, childIndent, end, ref index, map, ci);
                list.Add(map);
            }
            else
            {
                list.Add(ParseScalarOrFlow(item));
            }
        }
    }

    static int NextMeaningful(string[] lines, int from, int end) =>
        NextMeaningfulIndex(lines, from, end, out _);

    static int NextMeaningfulIndex(string[] lines, int from, int end, out int indent)
    {
        indent = 0;
        for (int i = from; i < end; i++)
        {
            string t = lines[i].Trim();
            if (t.Length == 0 || t.StartsWith('#')) continue;
            indent = IndentOf(lines[i], out _);
            return i;
        }
        return end;
    }

    static int FindKeySeparator(string content)
    {
        bool inSingle = false, inDouble = false;
        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle) inDouble = !inDouble;
            else if (c == ':' && !inSingle && !inDouble)
            {
                if (i + 1 >= content.Length || content[i + 1] == ' ') return i;
            }
            else if (c == '#' && !inSingle && !inDouble && i > 0 && content[i - 1] == ' ') return -1;
        }
        return -1;
    }

    static object? ParseScalarOrFlow(string value)
    {
        value = value.Trim();
        if (value.StartsWith('[') && value.EndsWith(']'))
        {
            var list = new List<object?>();
            string inner = value[1..^1].Trim();
            if (inner.Length == 0) return list;
            foreach (string part in inner.Split(','))
                list.Add(ParseScalar(part.Trim()));
            return list;
        }
        return ParseScalar(value);
    }

    static object? ParseScalar(string value)
    {
        value = value.Trim();
        if (value.Length == 0) return null;
        if (value.StartsWith('"') && value.EndsWith('"') && value.Length >= 2)
            return value[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        if (value.StartsWith('\'') && value.EndsWith('\'') && value.Length >= 2)
            return value[1..^1].Replace("''", "'");
        int hash = value.IndexOf(" #", StringComparison.Ordinal);
        if (hash >= 0) value = value[..hash].Trim();
        if (value.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        if (value.Equals("null", StringComparison.OrdinalIgnoreCase) || value == "~") return null;
        if (long.TryParse(value, out long l)) return l;
        if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d)) return d;
        return value;
    }

    static string Unquote(string s) => s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')) ? s[1..^1] : s;

    public static string? Str(Dictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out object? v) && v is string s ? s : null;

    public static long Long(Dictionary<string, object?> map, string key, long fallback = 0) =>
        map.TryGetValue(key, out object? v) && v is long l ? l : fallback;

    public static bool Bool(Dictionary<string, object?> map, string key, bool fallback = false)
    {
        if (!map.TryGetValue(key, out object? v)) return fallback;
        return v switch
        {
            bool b => b,
            string s => s.Equals("true", StringComparison.OrdinalIgnoreCase),
            _ => fallback,
        };
    }
}
