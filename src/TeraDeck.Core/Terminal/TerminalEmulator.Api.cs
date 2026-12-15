using System.Text;

namespace TeraDeck.Core.Terminal;

public sealed partial class TerminalEmulator
{
    /// <summary>当前可见行的只读视图（不含回滚缓冲）。</summary>
    public ReadOnlySpan<TerminalCell> GetLine(int y)
    {
        if (y < 0 || y >= _rows) return ReadOnlySpan<TerminalCell>.Empty;
        return _lines[y];
    }

    /// <summary>
    /// 按“总行索引”取行：0 .. ScrollbackCount-1 为回滚缓冲（旧→新），之后为可见屏 0..Rows-1。
    /// </summary>
    public ReadOnlySpan<TerminalCell> GetLineByIndex(int index)
    {
        int scrollback = _scrollback.Count;
        if (index < 0) return ReadOnlySpan<TerminalCell>.Empty;
        if (index < scrollback)
        {
            LinkedListNode<TerminalCell[]>? node = _scrollback.First;
            int skip = index;
            if (node is null) return ReadOnlySpan<TerminalCell>.Empty;
            // 双向遍历：靠近尾部时从尾部走，靠近头部时从头部走。
            if (index < scrollback - 1 - index)
            {
                for (int i = 0; i < skip && node is not null; i++) node = node.Next;
            }
            else
            {
                node = _scrollback.Last;
                for (int i = 0; i < scrollback - 1 - skip && node is not null; i++) node = node.Previous;
            }
            return node?.Value ?? ReadOnlySpan<TerminalCell>.Empty;
        }
        int y = index - scrollback;
        return y >= 0 && y < _rows ? _lines[y] : ReadOnlySpan<TerminalCell>.Empty;
    }

    /// <summary>返回可见区第 y 行的纯文本（去掉行尾空格与宽字符占位格）。</summary>
    public string GetLineText(int y)
    {
        if (y < 0 || y >= _rows) return string.Empty;
        return LineToString(_lines[y], trimEnd: true);
    }

    /// <summary>按总行索引取文本（回滚 + 可见）。</summary>
    public string GetLineTextByIndex(int index)
    {
        ReadOnlySpan<TerminalCell> line = GetLineByIndex(index);
        if (line.Length == 0) return string.Empty;
        return LineToString(line, trimEnd: true);
    }

    /// <summary>可见区全部文本，按行拼接。</summary>
    public string GetVisibleText()
    {
        var sb = new StringBuilder(_rows * (_cols + 1));
        for (int y = 0; y < _rows; y++)
        {
            if (y > 0) sb.Append('\n');
            sb.Append(GetLineText(y));
        }
        return sb.ToString();
    }

    /// <summary>回滚缓冲中第 index 行（0 = 最旧行）的文本。</summary>
    public string GetScrollbackLineText(int index)
    {
        if (index < 0 || index >= _scrollback.Count) return string.Empty;
        return GetLineTextByIndex(index);
    }

    private static string LineToString(ReadOnlySpan<TerminalCell> line, bool trimEnd)
    {
        var sb = new StringBuilder(line.Length);
        int lastVisible = -1;
        for (int x = 0; x < line.Length; x++)
        {
            ref readonly TerminalCell c = ref line[x];
            // 宽字符占两格：尾随占位格是空填充，文本里不应出现占位空格。
            if (c.IsWideTrailing) continue;
            // 尾部 trim 只去掉尾随空白与 NUL；宽字符占位格已被跳过，不会影响末尾判定。
            if (trimEnd && (c.Rune.Value == ' ' || c.Rune.Value == 0))
            {
                sb.Append(c.Rune.Value == 0 ? '\0' : ' ');
                continue;
            }
            sb.Append(c.Rune.ToString());
            lastVisible = sb.Length;
        }
        if (trimEnd && lastVisible < sb.Length) sb.Length = Math.Max(0, lastVisible);
        return sb.ToString();
    }

    /// <summary>读取指定屏幕坐标的单元格（越界返回空格）。</summary>
    public TerminalCell GetCell(int x, int y)
    {
        if (y < 0 || y >= _rows || x < 0 || x >= _cols) return default;
        return _lines[y][x];
    }

    /// <summary>设置选择范围（屏幕坐标，含端点；Start 在 End 之后会自动归一化）。</summary>
    public void SelectRange(int startX, int startY, int endX, int endY)
    {
        startX = Math.Clamp(startX, 0, Math.Max(0, _cols - 1));
        endX = Math.Clamp(endX, 0, Math.Max(0, _cols - 1));
        startY = Math.Clamp(startY, -_scrollback.Count, _rows - 1);
        endY = Math.Clamp(endY, -_scrollback.Count, _rows - 1);
        _selection = new TerminalSelection(startX, startY, endX, endY, true);
    }

    public void ClearSelection() => _selection = default;

    /// <summary>按当前选择范围提取文本（行尾不补空格，跨行用 <paramref name="lineSeparator"/>）。</summary>
    public string GetSelectionText(string lineSeparator = "\n")
    {
        if (!_selection.Active) return string.Empty;
        (int sx, int sy, int ex, int ey) = NormalizeSelection();
        int minIndex = -_scrollback.Count;
        sy = Math.Clamp(sy, minIndex, _rows - 1);
        ey = Math.Clamp(ey, minIndex, _rows - 1);
        var sb = new StringBuilder();
        for (int y = sy; y <= ey; y++)
        {
            if (y > sy) sb.Append(lineSeparator);
            ReadOnlySpan<TerminalCell> line = GetLineByIndex(y + _scrollback.Count);
            int x0 = y == sy ? sx : 0;
            int x1 = y == ey ? ex : _cols - 1;
            x0 = Math.Clamp(x0, 0, Math.Max(0, line.Length - 1));
            x1 = Math.Clamp(x1, 0, Math.Max(0, line.Length - 1));
            int trimEnd = x1;
            if (y != ey)
            {
                while (trimEnd >= x0)
                {
                    ref readonly TerminalCell c = ref line[trimEnd];
                    if (c.IsWideTrailing || c.Rune.Value == ' ' || c.Rune.Value == 0) trimEnd--;
                    else break;
                }
            }
            for (int x = x0; x <= trimEnd; x++)
            {
                ref readonly TerminalCell c = ref line[x];
                if (c.IsWideTrailing) continue;
                sb.Append(c.Rune.ToString());
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// 调整终端尺寸：行/列变化时保留光标所在内容。行数减少时多余顶部行进入回滚缓冲（主屏），
    /// 行数增加时从回滚缓冲取回顶部行；列变化时对每行裁切或补齐。
    /// </summary>
    public void Resize(int cols, int rows)
    {
        if (cols < 1) cols = 1;
        if (rows < 1) rows = 1;
        if (cols == _cols && rows == _rows) return;

        if (!_alternateScreen)
        {
            if (rows > _rows)
            {
                int add = rows - _rows;
                for (int i = 0; i < add; i++)
                {
                    if (_scrollback.Count > 0)
                    {
                        // 依次从回滚末尾取最近行插到屏幕顶部：后插入的行在上方，最终顺序与原始历史一致。
                        TerminalCell[] pulled = _scrollback.Last!.Value;
                        _scrollback.RemoveLast();
                        _lines.Insert(0, ResizeLine(pulled, cols));
                    }
                    else
                    {
                        _lines.Insert(0, MakeBlankLine(cols));
                    }
                    _cursorY++;
                }
            }
            else if (rows < _rows)
            {
                int remove = _rows - rows;
                for (int i = 0; i < remove; i++)
                {
                    TerminalCell[] top = _lines[0];
                    _lines.RemoveAt(0);
                    if (_cursorY > 0) _cursorY--;
                    if (_maxScrollback > 0)
                    {
                        _scrollback.AddLast(top);
                        while (_scrollback.Count > _maxScrollback) _scrollback.RemoveFirst();
                    }
                }
            }
        }
        else
        {
            if (rows > _rows)
            {
                while (_lines.Count < rows) _lines.Add(MakeBlankLine(cols));
            }
            else if (rows < _rows)
            {
                while (_lines.Count > rows) _lines.RemoveAt(_lines.Count - 1);
            }
        }

        for (int y = 0; y < _lines.Count; y++)
            _lines[y] = ResizeLine(_lines[y], cols);

        if (_primaryLines is { Count: > 0 } primary)
        {
            for (int y = 0; y < primary.Count; y++)
                primary[y] = ResizeLine(primary[y], cols);
        }

        _cols = cols;
        _rows = rows;
        _top = 0;
        _bottom = rows - 1;
        _cursorX = Math.Clamp(_cursorX, 0, cols - 1);
        _cursorY = Math.Clamp(_cursorY, 0, rows - 1);
        _savedCursorX = Math.Clamp(_savedCursorX, 0, cols - 1);
        _savedCursorY = Math.Clamp(_savedCursorY, 0, rows - 1);
        _wrapPending = false;
        _selection = default;
    }

    private static TerminalCell[] MakeBlankLine(int cols)
    {
        var line = CreateLine(cols);
        return line;
    }

    private static TerminalCell[] ResizeLine(TerminalCell[] source, int cols)
    {
        if (source.Length == cols) return source;
        var result = CreateLine(cols);
        int copy = Math.Min(cols, source.Length);
        Array.Copy(source, result, copy);
        // 裁切边界若落在宽字符中间，结果最后一格是它的尾随占位：清成普通空格。
        if (source.Length > cols && result[cols - 1].IsWideTrailing)
        {
            ref TerminalCell last = ref result[cols - 1];
            last.IsWideTrailing = false;
            last.Rune = new Rune(' ');
        }
        return result;
    }

    /// <summary>测试/诊断用：清空回滚缓冲。</summary>
    public void ClearScrollback() => _scrollback.Clear();
}
