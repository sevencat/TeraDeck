using System.Buffers;
using System.Text;

namespace TeraDeck.Core.Terminal;

/// <summary>终端单元格属性位。</summary>
[Flags]
public enum TerminalAttributes : byte
{
    None = 0,
    Bold = 1 << 0,
    Dim = 1 << 1,
    Italic = 1 << 2,
    Underline = 1 << 3,
    Blink = 1 << 4,
    Inverse = 1 << 5,
    Invisible = 1 << 6,
    Strike = 1 << 7,
}

/// <summary>终端单元格（值类型，避免逐格分配）。</summary>
public struct TerminalCell : IEquatable<TerminalCell>
{
    public Rune Rune;
    /// <summary>宽字符占两格时，尾随占位格为 true。</summary>
    public bool IsWideTrailing;
    public int Foreground;
    public int Background;
    public TerminalAttributes Attributes;

    public bool IsEmpty => Rune.Value == 0;

    public bool Equals(TerminalCell other) =>
        Rune.Value == other.Rune.Value && IsWideTrailing == other.IsWideTrailing &&
        Foreground == other.Foreground && Background == other.Background && Attributes == other.Attributes;

    public override bool Equals(object? obj) => obj is TerminalCell other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Rune.Value, IsWideTrailing, Foreground, Background, (byte)Attributes);
}

public readonly record struct TerminalCursor(int X, int Y, bool Visible)
{
    public bool Equals(in TerminalCursor other) => X == other.X && Y == other.Y && Visible == other.Visible;
}

public readonly record struct TerminalSelection(int StartX, int StartY, int EndX, int EndY, bool Active)
{
    public bool Equals(in TerminalSelection other) =>
        StartX == other.StartX && StartY == other.StartY && EndX == other.EndX && EndY == other.EndY && Active == other.Active;
}

public readonly record struct TerminalScrollRegion(int Top, int Bottom);

/// <summary>
/// 增量 VT 解析器：对 <see cref="Feed"/> 传入的字节流做无分配（除 OSC/UTF-8 暂存外）状态机解析，
/// 处理 CSI/ESC/OSC/DCS 以及 UTF-8 多字节截断，直接写入 <see cref="TerminalEmulator"/>。
/// </summary>
public sealed partial class TerminalEmulator
{
    // 颜色索引：0..255 为调色板（0..15 默认/ANSI，16..231 立方，232..255 灰度）；
    // DefaultForeground/DefaultBackground 为哨兵；-2 表示 24 位默认前景，-3 表示 24 位默认背景。
    public const int DefaultForeground = -1;
    public const int DefaultBackground = -2;
    public const int DefaultForegroundRgb = -3;
    public const int DefaultBackgroundRgb = -4;

    private enum ParserState : byte
    {
        Ground,
        Escape,
        EscapeIntermediate,
        CsiEntry,
        CsiParam,
        CsiIntermediate,
        CsiIgnore,
        OscString,
        DcsEntry,
        DcsParam,
        DcsIntermediate,
        DcsIgnore,
        DcsPassthrough,
        SosPmApcString,
    }

    private enum CharsetState : byte
    {
        Utf8,
        Ascii,
    }

    private readonly int _maxScrollback;
    private readonly int _initialCols;
    private readonly int _initialRows;

    private List<TerminalCell[]> _lines = new();
    private readonly LinkedList<TerminalCell[]> _scrollback = new();
    private List<TerminalCell[]>? _primaryLines;
    private int _primaryCursorX;
    private int _primaryCursorY;

    private int _cols;
    private int _rows;
    private int _cursorX;
    private int _cursorY;
    private int _savedCursorX;
    private int _savedCursorY;
    private TerminalCell _savedPen;
    private int _top = 0;
    private int _bottom;
    private bool _originMode;
    private bool _autoWrap = true;
    private bool _wrapPending;
    private bool _cursorVisible = true;
    private TerminalCell _pen;

    private bool _alternateScreen;
    private bool _bracketedPaste;
    private bool _applicationCursorKeys;
    private string _title = string.Empty;
    private string? _hypertext;

    private ParserState _state;
    private CharsetState _charset = CharsetState.Utf8;
    private readonly int[] _params = new int[32];
    private int _paramCount;
    private int _currentParam;
    private bool _currentParamHasValue;
    private bool _subParam;
    private char _prefix;
    private char _intermediate;
    private readonly StringBuilder _stringBuffer = new();

    private byte[] _utf8Buffer = new byte[4];
    private int _utf8Count;
    private int _utf8Expected;

    private TerminalSelection _selection;

    public TerminalEmulator(int cols = 80, int rows = 24, int maxScrollback = 5000)
    {
        if (cols < 1) throw new ArgumentOutOfRangeException(nameof(cols));
        if (rows < 1) throw new ArgumentOutOfRangeException(nameof(rows));
        _initialCols = cols;
        _initialRows = rows;
        _maxScrollback = Math.Max(0, maxScrollback);
        _cols = cols;
        _rows = rows;
        _bottom = rows - 1;
        _lines = new List<TerminalCell[]>(rows);
        for (int i = 0; i < rows; i++) _lines.Add(CreateLine(cols));
        ResetPen();
        _savedPen = _pen;
    }

    public int Columns => _cols;

    public int Rows => _rows;

    public int ScrollbackCount => _scrollback.Count;

    public int MaxScrollback => _maxScrollback;

    public bool AlternateScreen => _alternateScreen;

    public bool BracketedPaste => _bracketedPaste;

    public bool ApplicationCursorKeys => _applicationCursorKeys;

    public string Title => _title;

    public string? Hypertext => _hypertext;

    public TerminalCursor Cursor => new(_cursorX, _cursorY, _cursorVisible);

    public TerminalScrollRegion ScrollRegion => new(_top, _bottom);

    public TerminalSelection Selection => _selection;

    public bool OriginMode => _originMode;

    public bool AutoWrap => _autoWrap;

    public TerminalAttributes CurrentAttributes => _pen.Attributes;

    public int CurrentForeground => _pen.Foreground;

    public int CurrentBackground => _pen.Background;

    public bool HasSelection => _selection.Active;

    private static readonly int[] Palette = BuildPalette();

    private static int[] BuildPalette()
    {
        var palette = new int[256];
        int[] baseColors =
        [
            0x000000, 0xCD0000, 0x00CD00, 0xCDCD00, 0x0000EE, 0xCD00CD, 0x00CDCD, 0xE5E5E5,
            0x7F7F7F, 0xFF0000, 0x00FF00, 0xFFFF00, 0x5C5CFF, 0xFF00FF, 0x00FFFF, 0xFFFFFF,
        ];
        int[] steps = [0, 0x5F, 0x87, 0xAF, 0xD7, 0xFF];
        for (int i = 0; i < 16; i++) palette[i] = baseColors[i];
        for (int r = 0; r < 6; r++)
            for (int g = 0; g < 6; g++)
                for (int b = 0; b < 6; b++)
                    palette[16 + r * 36 + g * 6 + b] = (steps[r] << 16) | (steps[g] << 8) | steps[b];
        for (int i = 0; i < 24; i++)
        {
            int v = 8 + i * 10;
            palette[232 + i] = (v << 16) | (v << 8) | v;
        }
        return palette;
    }

    /// <summary>把颜色索引解析为 0xRRGGBB（24 位 RGB 用 0x1000000 | rgb 表示）。默认色返回 sentinel 本身。</summary>
    public static int ResolveColor(int color, int defaultRgb)
    {
        if (color == DefaultForeground || color == DefaultBackground) return defaultRgb;
        if ((color & 0x1000000) != 0) return color & 0xFFFFFF;
        if (color >= 0 && color < Palette.Length) return Palette[color];
        return defaultRgb;
    }

    private static TerminalCell[] CreateLine(int cols)
    {
        var line = new TerminalCell[cols];
        for (int i = 0; i < cols; i++)
            line[i] = new TerminalCell { Rune = new Rune(' '), Foreground = DefaultForeground, Background = DefaultBackground };
        return line;
    }

    private TerminalCell MakeBlank() => new() { Rune = new Rune(' '), Foreground = _pen.Foreground, Background = _pen.Background };

    private void ResetPen()
    {
        _pen = new TerminalCell { Rune = new Rune(' '), Foreground = DefaultForeground, Background = DefaultBackground };
    }

    private void LineFeed()
    {
        _wrapPending = false;
        if (_cursorY == _bottom)
            ScrollDown(1);
        else if (_cursorY < _rows - 1)
            _cursorY++;
    }

    private void ReverseIndex()
    {
        _wrapPending = false;
        if (_cursorY == _top)
            ScrollUp(1);
        else if (_cursorY > 0)
            _cursorY--;
    }

    /// <summary>在滚动区域内向下滚动（内容上移），顶部空出的行进入回滚缓冲（仅主屏）。</summary>
    private void ScrollDown(int count)
    {
        if (count <= 0) return;
        count = Math.Min(count, _bottom - _top + 1);
        for (int i = 0; i < count; i++)
        {
            TerminalCell[] removed = _lines[_top];
            _lines.RemoveAt(_top);
            if (!_alternateScreen)
            {
                _scrollback.AddLast(removed);
                while (_scrollback.Count > _maxScrollback)
                    _scrollback.RemoveFirst();
            }
            var blank = CreateLine(_cols);
            blank.AsSpan().Fill(MakeBlank());
            _lines.Insert(_bottom, blank);
        }
        if (_selection.Active)
        {
            // 屏幕坐标随内容上移而整体变化；越界则清除选择。
            _selection = new TerminalSelection(_selection.StartX, _selection.StartY - count, _selection.EndX, _selection.EndY - count, true);
            if (NormalizeSelection().EndY < 0)
                _selection = default;
        }
    }

    /// <summary>在滚动区域内向上滚动 count 行（新行从底部进入），用于 CSI S。</summary>
    private void ScrollUp(int count)
    {
        if (count <= 0) return;
        count = Math.Min(count, _bottom - _top + 1);
        // 区域顶部被挤出的行若在屏幕最上方（_top == 0）且为主屏，应进入回滚缓冲（向上滚动）。
        if (!_alternateScreen && _top == 0)
        {
            for (int i = 0; i < count; i++)
            {
                TerminalCell[] removed = _lines[_top];
                _lines.RemoveAt(_top);
                _scrollback.AddLast(removed);
                while (_scrollback.Count > _maxScrollback) _scrollback.RemoveFirst();
                var blank = MakeBlank();
                TerminalCell[] line = CreateLine(_cols);
                line.AsSpan().Fill(blank);
                _lines.Insert(_bottom, line);
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                TerminalCell[] removed = _lines[_bottom];
                _lines.RemoveAt(_bottom);
                var blank = MakeBlank();
                removed.AsSpan().Fill(blank);
                _lines.Insert(_top, removed);
            }
        }
        if (_selection.Active)
            _selection = default;
    }

    private void EraseCells(int x0, int x1, int y)
    {
        if (y < 0 || y >= _lines.Count) return;
        TerminalCell[] line = _lines[y];
        x0 = Math.Clamp(x0, 0, _cols);
        x1 = Math.Clamp(x1, 0, _cols);
        var blank = MakeBlank();
        for (int x = x0; x < x1; x++) line[x] = blank;
        if (x0 > 0 && line[x0 - 1].IsWideTrailing)
        {
            line[x0 - 1].IsWideTrailing = false;
            line[x0 - 1].Rune = new Rune(' ');
        }
        if (x1 < _cols && line[x1].IsWideTrailing)
        {
            line[x1].IsWideTrailing = false;
            line[x1].Rune = new Rune(' ');
        }
    }

    private void EraseDisplay(int mode)
    {
        switch (mode)
        {
            case 0:
                EraseCells(_cursorX, _cols, _cursorY);
                for (int y = _cursorY + 1; y < _rows; y++) EraseCells(0, _cols, y);
                break;
            case 1:
                for (int y = 0; y < _cursorY; y++) EraseCells(0, _cols, y);
                EraseCells(0, _cursorX + 1, _cursorY);
                break;
            case 2:
            case 3:
                for (int y = 0; y < _rows; y++) EraseCells(0, _cols, y);
                if (mode == 3) _scrollback.Clear();
                break;
        }
        _wrapPending = false;
    }

    private void EraseLine(int mode)
    {
        switch (mode)
        {
            case 0:
                EraseCells(_cursorX, _cols, _cursorY);
                break;
            case 1:
                EraseCells(0, _cursorX + 1, _cursorY);
                break;
            case 2:
                EraseCells(0, _cols, _cursorY);
                break;
        }
        _wrapPending = false;
    }

    private void InsertCharacters(int count)
    {
        if (count <= 0) return;
        if (_cursorX >= _cols) return;
        TerminalCell[] line = _lines[_cursorY];
        count = Math.Min(count, _cols - _cursorX);
        Array.Copy(line, _cursorX, line, _cursorX + count, _cols - _cursorX - count);
        var blank = MakeBlank();
        for (int x = _cursorX; x < _cursorX + count; x++) line[x] = blank;
        if (_cursorX > 0 && line[_cursorX - 1].IsWideTrailing)
            line[_cursorX - 1] = blank;
    }

    private void DeleteCharacters(int count)
    {
        if (count <= 0) return;
        if (_cursorX >= _cols) return;
        TerminalCell[] line = _lines[_cursorY];
        count = Math.Min(count, _cols - _cursorX);
        var blank = MakeBlank();
        Array.Copy(line, _cursorX + count, line, _cursorX, _cols - _cursorX - count);
        for (int x = _cols - count; x < _cols; x++) line[x] = blank;
    }

    private void InsertLines(int count)
    {
        if (count <= 0) return;
        if (_cursorY < _top || _cursorY > _bottom) return;
        count = Math.Min(count, _bottom - _cursorY + 1);
        var blank = MakeBlank();
        for (int i = 0; i < count; i++)
        {
            TerminalCell[] removed = _lines[_bottom];
            _lines.RemoveAt(_bottom);
            removed.AsSpan().Fill(blank);
            _lines.Insert(_cursorY, removed);
        }
    }

    private void DeleteLines(int count)
    {
        if (count <= 0) return;
        if (_cursorY < _top || _cursorY > _bottom) return;
        count = Math.Min(count, _bottom - _cursorY + 1);
        var blank = MakeBlank();
        for (int i = 0; i < count; i++)
        {
            TerminalCell[] removed = _lines[_cursorY];
            _lines.RemoveAt(_cursorY);
            removed.AsSpan().Fill(blank);
            _lines.Insert(_bottom, removed);
        }
    }

    private int ParamAt(int index, int fallback = 1)
    {
        if (index >= _paramCount) return fallback;
        return _params[index] == 0 ? fallback : _params[index];
    }

    private bool IsSet(int index) => index < _paramCount && _params[index] != 0;

    private void EnterAlternateScreen(bool clear)
    {
        if (!_alternateScreen)
        {
            _primaryLines = [.. _lines];
            _primaryCursorX = _cursorX;
            _primaryCursorY = _cursorY;
            _alternateScreen = true;
        }
        _lines = new List<TerminalCell[]>(_rows);
        var blank = MakeBlank();
        for (int i = 0; i < _rows; i++)
        {
            var line = CreateLine(_cols);
            if (clear) line.AsSpan().Fill(blank);
            _lines.Add(line);
        }
        _top = 0;
        _bottom = _rows - 1;
        _wrapPending = false;
        if (clear)
        {
            _cursorX = 0;
            _cursorY = 0;
        }
    }

    private void ExitAlternateScreen()
    {
        if (!_alternateScreen) return;
        _alternateScreen = false;
        _lines = _primaryLines is { } primary
            ? ResizeLines(primary, _cols, _rows)
            : CreateEmptyLines(_cols, _rows);
        _primaryLines = null;
        // 备屏内不触碰保存光标槽（DECSC / 1049 的保存状态），退出时恢复进入前的光标。
        _cursorX = Math.Clamp(_primaryCursorX, 0, _cols - 1);
        _cursorY = Math.Clamp(_primaryCursorY, 0, _rows - 1);
        _wrapPending = false;
        _top = 0;
        _bottom = _rows - 1;
    }

    private static List<TerminalCell[]> CreateEmptyLines(int cols, int rows)
    {
        var result = new List<TerminalCell[]>(rows);
        for (int y = 0; y < rows; y++) result.Add(CreateLine(cols));
        return result;
    }

    private static List<TerminalCell[]> ResizeLines(List<TerminalCell[]> source, int cols, int rows)
    {
        var result = new List<TerminalCell[]>(rows);
        for (int y = 0; y < rows; y++)
        {
            TerminalCell[] src = y < source.Count ? source[y] : Array.Empty<TerminalCell>();
            var line = CreateLine(cols);
            int copy = Math.Min(cols, src.Length);
            Array.Copy(src, line, copy);
            result.Add(line);
        }
        return result;
    }

    private void SetCursor(int x, int y)
    {
        _cursorX = Math.Clamp(x, 0, _cols - 1);
        _cursorY = _originMode ? Math.Clamp(y + _top, _top, _bottom) : Math.Clamp(y, 0, _rows - 1);
        _wrapPending = false;
    }

    private void MoveCursor(int dx, int dy)
    {
        int nx = _cursorX + dx;
        int ny = _cursorY + dy;
        _cursorX = Math.Clamp(nx, 0, _cols - 1);
        _cursorY = _originMode ? Math.Clamp(ny, _top, _bottom) : Math.Clamp(ny, 0, _rows - 1);
        _wrapPending = false;
    }

    private void SaveCursor()
    {
        _savedCursorX = _cursorX;
        _savedCursorY = _cursorY;
        _savedPen = _pen;
    }

    private void RestoreCursor()
    {
        _cursorX = Math.Clamp(_savedCursorX, 0, _cols - 1);
        _cursorY = Math.Clamp(_savedCursorY, 0, _rows - 1);
        _pen = _savedPen;
        _wrapPending = false;
    }

    private (int StartX, int StartY, int EndX, int EndY) NormalizeSelection()
    {
        int sx = _selection.StartX, sy = _selection.StartY, ex = _selection.EndX, ey = _selection.EndY;
        if (sy > ey || (sy == ey && sx > ex))
            (sx, sy, ex, ey) = (ex, ey, sx, sy);
        return (sx, sy, ex, ey);
    }

    private void SetScrollRegion(int top, int bottom)
    {
        if (top < 1) top = 1;
        if (bottom < 1) bottom = _rows;
        if (top > _rows) top = _rows;
        if (bottom > _rows) bottom = _rows;
        if (bottom <= top)
        {
            _top = 0;
            _bottom = _rows - 1;
        }
        else
        {
            _top = top - 1;
            _bottom = bottom - 1;
        }
        _wrapPending = false;
        // DECSTBM 按规范把光标归位到原点（origin mode 时是区域左上，否则是屏幕左上）。
        _cursorX = 0;
        _cursorY = _originMode ? _top : 0;
    }

    private void FullReset()
    {
        _alternateScreen = false;
        _primaryLines = null;
        _lines = CreateEmptyLines(_cols, _rows);
        _scrollback.Clear();
        _top = 0;
        _bottom = _rows - 1;
        _cursorX = 0;
        _cursorY = 0;
        _wrapPending = false;
        _originMode = false;
        _autoWrap = true;
        _cursorVisible = true;
        _bracketedPaste = false;
        _applicationCursorKeys = false;
        _charset = CharsetState.Utf8;
        _title = string.Empty;
        ResetPen();
        _savedPen = _pen;
        _savedCursorX = 0;
        _savedCursorY = 0;
        _selection = default;
    }
}
