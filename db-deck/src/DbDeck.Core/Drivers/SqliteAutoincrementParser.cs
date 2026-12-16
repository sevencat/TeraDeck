using System.Text;

namespace DbDeck.Core.Drivers;

/// <summary>
/// 对应 dbx <c>parse_sqlite_autoincrement_pk_columns</c>：解析 SQLite <c>CREATE TABLE</c> 语句，
/// 返回可被视为 rowid 别名自动递增主键（省略 INSERT 时由 SQLite 自动赋值）的小写列名集合。
/// </summary>
internal static class SqliteAutoincrementParser
{
    private enum TokenKind
    {
        Identifier,
        Keyword,
        Punct,
        Other,
    }

    private sealed class Token
    {
        public string Value { get; }
        public TokenKind Kind { get; }

        public Token(string value, TokenKind kind)
        {
            Value = value;
            Kind = kind;
        }
    }

    private sealed class ColumnDefinition
    {
        public string Name { get; init; } = "";
        public bool IsIntegerType { get; init; }
        public bool HasInlinePk { get; init; }
    }

    private sealed class CreateTableBody
    {
        public string Body { get; init; } = "";
        public string Tail { get; init; } = "";
    }

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "constraint", "primary", "key", "not", "null", "default", "unique", "check", "foreign",
        "references", "on", "delete", "update", "cascade", "set", "restrict", "no", "action",
        "deferrable", "initially", "deferred", "immediate", "match", "collate", "autoincrement",
        "asc", "desc", "generated", "always", "stored", "virtual", "as",
    };

    public static HashSet<string> Parse(string? createSql)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (createSql is null) return result;
        CreateTableBody? extracted = ExtractCreateTableBody(createSql);
        if (extracted is null) return result;
        if (HasWithoutRowidClause(extracted.Tail)) return result;

        List<string> entries = SplitTableBodyEntries(extracted.Body);

        // 第一遍：查找表级单列 PRIMARY KEY (col)。
        string? tableLevelPk = null;
        bool hasCompositeTablePk = false;
        foreach (string entry in entries)
        {
            List<string>? cols = ParseTableLevelPrimaryKey(entry);
            if (cols is null) continue;
            if (cols.Count == 1)
            {
                if (tableLevelPk is null && !hasCompositeTablePk) tableLevelPk = cols[0];
            }
            else if (cols.Count > 1)
            {
                hasCompositeTablePk = true;
                tableLevelPk = null;
            }
        }
        if (hasCompositeTablePk) return result;

        var found = new HashSet<string>(StringComparer.Ordinal);
        int inlinePkCount = 0;
        string? inlinePkCandidate = null;
        foreach (string entry in entries)
        {
            if (ParseTableLevelPrimaryKey(entry) is not null) continue;
            if (IsTableLevelConstraint(entry)) continue;
            ColumnDefinition? column = ParseColumnDefinition(entry);
            if (column is null) continue;
            if (column.HasInlinePk)
            {
                inlinePkCount++;
                inlinePkCandidate = column.Name;
                if (column.IsIntegerType) found.Add(column.Name);
            }
            if (tableLevelPk is not null)
            {
                if (tableLevelPk.Equals(column.Name, StringComparison.OrdinalIgnoreCase) && column.IsIntegerType)
                    found.Add(column.Name);
            }
        }

        // 多个内联 PRIMARY KEY 列表示复合键——清除内联匹配。
        if (inlinePkCount > 1)
        {
            if (inlinePkCandidate is not null) found.Remove(inlinePkCandidate);
            var toRemove = new List<string>();
            foreach (string entry in entries)
            {
                ColumnDefinition? column = ParseColumnDefinition(entry);
                if (column is not null && column.HasInlinePk && found.Contains(column.Name)) toRemove.Add(column.Name);
            }
            foreach (string name in toRemove) found.Remove(name);
        }
        return found;
    }

    private static CreateTableBody? ExtractCreateTableBody(string createSql)
    {
        string stripped = StripSqlComments(createSql);
        string lower = SqlitePaths.AsciiLower(stripped);
        if (!lower.Contains("create", StringComparison.Ordinal) || !lower.Contains("table", StringComparison.Ordinal)) return null;
        int start = stripped.IndexOf('(');
        if (start < 0) return null;
        int depth = 0;
        int? end = null;
        int i = start;
        while (i < stripped.Length)
        {
            char ch = stripped[i];
            if (ch == '(')
            {
                depth++;
                i++;
            }
            else if (ch == ')')
            {
                depth--;
                if (depth == 0)
                {
                    end = i;
                    break;
                }
                i++;
            }
            else if (ch is '\'' or '"' or '`')
            {
                char quote = ch;
                i++;
                while (i < stripped.Length)
                {
                    char qch = stripped[i];
                    i++;
                    if (qch == quote)
                    {
                        if (i < stripped.Length && stripped[i] == quote)
                        {
                            i++;
                            continue;
                        }
                        break;
                    }
                }
            }
            else if (ch == '[')
            {
                i++;
                while (i < stripped.Length && stripped[i] != ']') i++;
                if (i < stripped.Length) i++;
            }
            else
            {
                i++;
            }
        }
        if (end is null) return null;
        return new CreateTableBody
        {
            Body = stripped.Substring(start + 1, end.Value - start - 1),
            Tail = stripped.Substring(end.Value + 1),
        };
    }

    private static bool HasWithoutRowidClause(string tail)
    {
        string normalized = string.Join(" ", tail.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        return normalized.Contains("without rowid", StringComparison.Ordinal);
    }

    private static string StripSqlComments(string input)
    {
        var output = new StringBuilder(input.Length);
        int i = 0;
        int len = input.Length;
        while (i < len)
        {
            char c = input[i];
            if (c == '-' && i + 1 < len && input[i + 1] == '-')
            {
                i += 2;
                while (i < len && input[i] != '\n') i++;
            }
            else if (c == '/' && i + 1 < len && input[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(input[i] == '*' && input[i + 1] == '/')) i++;
                if (i + 1 < len) i += 2;
                else i = len;
            }
            else if (c is '\'' or '"' or '`')
            {
                char quote = c;
                output.Append(c);
                i++;
                while (i < len)
                {
                    char qc = input[i];
                    output.Append(qc);
                    if (qc == quote)
                    {
                        if (i + 1 < len && input[i + 1] == quote)
                        {
                            output.Append(quote);
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    i++;
                }
            }
            else if (c == '[')
            {
                output.Append('[');
                i++;
                while (i < len)
                {
                    char qc = input[i];
                    output.Append(qc);
                    i++;
                    if (qc == ']') break;
                }
            }
            else
            {
                output.Append(c);
                i++;
            }
        }
        return output.ToString();
    }

    private static List<string> SplitTableBodyEntries(string body)
    {
        var entries = new List<string>();
        var current = new StringBuilder();
        int depth = 0;
        int i = 0;
        int len = body.Length;
        while (i < len)
        {
            char ch = body[i];
            i++;
            if (ch == '(')
            {
                depth++;
                current.Append(ch);
            }
            else if (ch == ')')
            {
                depth = Math.Max(0, depth - 1);
                current.Append(ch);
            }
            else if (ch == ',' && depth == 0)
            {
                string trimmed = current.ToString().Trim();
                if (trimmed.Length > 0) entries.Add(trimmed);
                current.Clear();
            }
            else if (ch is '\'' or '"' or '`')
            {
                char quote = ch;
                current.Append(ch);
                while (i < len)
                {
                    char qch = body[i];
                    i++;
                    current.Append(qch);
                    if (qch == quote)
                    {
                        if (i < len && body[i] == quote)
                        {
                            current.Append(body[i]);
                            i++;
                            continue;
                        }
                        break;
                    }
                }
            }
            else if (ch == '[')
            {
                current.Append(ch);
                while (i < len)
                {
                    char qch = body[i];
                    i++;
                    current.Append(qch);
                    if (qch == ']') break;
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        string last = current.ToString().Trim();
        if (last.Length > 0) entries.Add(last);
        return entries;
    }

    private static ColumnDefinition? ParseColumnDefinition(string entry)
    {
        var tokens = TokenizeEntry(entry);
        if (tokens.Count == 0) return null;
        if (tokens[0].Kind == TokenKind.Keyword && tokens[0].Value.Equals("constraint", StringComparison.OrdinalIgnoreCase) && tokens.Count >= 2)
            return null;
        Token nameToken = tokens[0];
        tokens.RemoveAt(0);
        if (nameToken.Kind != TokenKind.Identifier) return null;
        string nameLower = SqlitePaths.AsciiLower(nameToken.Value);

        bool isIntegerType = false;
        if (tokens.Count > 0)
        {
            Token first = tokens[0];
            if (first.Kind == TokenKind.Identifier)
            {
                if (first.Value.Equals("integer", StringComparison.OrdinalIgnoreCase)) isIntegerType = true;
                tokens.RemoveAt(0);
                if (tokens.Count > 0 && tokens[0].Value == "(")
                {
                    int depth = 0;
                    while (tokens.Count > 0)
                    {
                        Token t = tokens[0];
                        tokens.RemoveAt(0);
                        if (t.Value == "(") depth++;
                        else if (t.Value == ")")
                        {
                            depth = Math.Max(0, depth - 1);
                            if (depth == 0) break;
                        }
                    }
                }
            }
        }

        bool hasInlinePk = TokensContainPrimaryKey(tokens);
        return new ColumnDefinition { Name = nameLower, IsIntegerType = isIntegerType, HasInlinePk = hasInlinePk };
    }

    private static bool TokensContainPrimaryKey(List<Token> tokens)
    {
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.Keyword && tokens[i].Value.Equals("primary", StringComparison.OrdinalIgnoreCase)
                && tokens[i + 1].Kind == TokenKind.Keyword && tokens[i + 1].Value.Equals("key", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsTableLevelConstraint(string entry)
    {
        string lower = SqlitePaths.AsciiLower(entry.TrimStart());
        return lower.StartsWith("constraint", StringComparison.Ordinal)
            || lower.StartsWith("primary key", StringComparison.Ordinal)
            || lower.StartsWith("unique", StringComparison.Ordinal)
            || lower.StartsWith("check", StringComparison.Ordinal)
            || lower.StartsWith("foreign key", StringComparison.Ordinal);
    }

    private static List<string>? ParseTableLevelPrimaryKey(string entry)
    {
        List<Token> tokens = TokenizeEntry(entry);
        int idx = 0;
        if (idx < tokens.Count && tokens[idx].Kind == TokenKind.Keyword && tokens[idx].Value.Equals("constraint", StringComparison.OrdinalIgnoreCase))
        {
            idx++;
            if (idx < tokens.Count && tokens[idx].Kind == TokenKind.Identifier) idx++;
        }
        if (idx + 1 >= tokens.Count) return null;
        if (!(tokens[idx].Kind == TokenKind.Keyword && tokens[idx].Value.Equals("primary", StringComparison.OrdinalIgnoreCase)
            && tokens[idx + 1].Kind == TokenKind.Keyword && tokens[idx + 1].Value.Equals("key", StringComparison.OrdinalIgnoreCase)))
            return null;
        idx += 2;
        if (idx >= tokens.Count || tokens[idx].Value != "(") return null;
        idx++;
        var cols = new List<string>();
        while (idx < tokens.Count && tokens[idx].Value != ")")
        {
            if (tokens[idx].Kind == TokenKind.Identifier) cols.Add(SqlitePaths.AsciiLower(tokens[idx].Value));
            idx++;
            while (idx < tokens.Count && tokens[idx].Value != "," && tokens[idx].Value != ")") idx++;
            if (idx < tokens.Count && tokens[idx].Value == ",") idx++;
        }
        return cols;
    }

    private static List<Token> TokenizeEntry(string entry)
    {
        var tokens = new List<Token>();
        int i = 0;
        int len = entry.Length;
        while (i < len)
        {
            char ch = entry[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }
            if (ch is '"' or '`')
            {
                char quote = ch;
                i++;
                var value = new StringBuilder();
                while (i < len)
                {
                    char qch = entry[i];
                    i++;
                    if (qch == quote)
                    {
                        if (i < len && entry[i] == quote)
                        {
                            value.Append(quote);
                            i++;
                            continue;
                        }
                        break;
                    }
                    value.Append(qch);
                }
                tokens.Add(new Token(value.ToString(), TokenKind.Identifier));
                continue;
            }
            if (ch == '[')
            {
                i++;
                var value = new StringBuilder();
                while (i < len)
                {
                    char qch = entry[i];
                    i++;
                    if (qch == ']') break;
                    value.Append(qch);
                }
                tokens.Add(new Token(value.ToString(), TokenKind.Identifier));
                continue;
            }
            if (ch == '\'')
            {
                i++;
                while (i < len)
                {
                    char qch = entry[i];
                    i++;
                    if (qch == '\'')
                    {
                        if (i < len && entry[i] == '\'')
                        {
                            i++;
                            continue;
                        }
                        break;
                    }
                }
                continue;
            }
            if (ch is '(' or ')' or ',')
            {
                i++;
                tokens.Add(new Token(ch.ToString(), TokenKind.Punct));
                continue;
            }
            if (char.IsAsciiLetter(ch) || ch == '_')
            {
                var value = new StringBuilder();
                while (i < len && (char.IsAsciiLetterOrDigit(entry[i]) || entry[i] == '_'))
                {
                    value.Append(entry[i]);
                    i++;
                }
                string text = value.ToString();
                TokenKind kind = IsSqlKeyword(text) ? TokenKind.Keyword : TokenKind.Identifier;
                tokens.Add(new Token(text, kind));
                continue;
            }
            i++;
            tokens.Add(new Token(ch.ToString(), TokenKind.Other));
        }
        return tokens;
    }

    private static bool IsSqlKeyword(string value) => Keywords.Contains(SqlitePaths.AsciiLower(value));
}
