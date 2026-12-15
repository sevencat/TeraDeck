using System.Buffers;
using System.Text;

namespace TeraDeck.Core.Terminal;

public sealed partial class TerminalEmulator
{
    /// <summary>喂入后端原始输出字节；UTF-8 多字节序列被分片截断时自动暂存到下次。</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            if (_utf8Count > 0)
            {
                if ((b & 0xC0) == 0x80)
                {
                    _utf8Buffer[_utf8Count++] = b;
                    if (_utf8Count == _utf8Expected)
                    {
                        DecodeUtf8Buffer();
                        _utf8Count = 0;
                        _utf8Expected = 0;
                    }
                    continue;
                }
                // 截断的序列：先输出替换字符，再按普通字节处理当前字节。
                EmitRune(Rune.ReplacementChar);
                _utf8Count = 0;
                _utf8Expected = 0;
            }

            if (b < 0x80)
            {
                ProcessByte(b);
                continue;
            }

            if (_state != ParserState.Ground && _state != ParserState.OscString)
            {
                // 控制序列内部只接受 ASCII。
                continue;
            }

            if (_charset == CharsetState.Ascii)
            {
                // DEC 特殊图形字符集：0x60..0x7E 直接映射为替代形状。
                ProcessByte((byte)(b & 0x7F));
                continue;
            }
            if (b < 0xC2 || b > 0xF4)
            {
                EmitRune(Rune.ReplacementChar);
                continue;
            }
            int expected = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : 2;
            _utf8Buffer[0] = b;
            _utf8Count = 1;
            _utf8Expected = expected;
        }
    }

    private void DecodeUtf8Buffer()
    {
        OperationStatus status = Rune.DecodeFromUtf8(_utf8Buffer.AsSpan(0, _utf8Count), out Rune rune, out _);
        if (status != OperationStatus.Done)
        {
            EmitRune(Rune.ReplacementChar);
            return;
        }
        EmitRune(rune);
    }

    private void EmitRune(Rune rune)
    {
        if (_state == ParserState.Ground)
        {
            PutRune(rune);
            return;
        }
        if (rune.Value < 0x80)
            ProcessByte((byte)rune.Value);
    }

    /// <summary>把码点写入屏幕（处理延迟换行、宽字符占两格、自动换行与插入模式）。</summary>
    private void PutRune(Rune rune)
    {
        int width = GetRuneWidth(rune);
        if (width == 0) return;
        if (_wrapPending)
        {
            _wrapPending = false;
            _cursorX = 0;
            LineFeed();
        }
        if (width == 2 && _cursorX == _cols - 1)
        {
            // 宽字符放不下当前行最后一列：自动换行开启时先换行，否则放在最后两列。
            if (_autoWrap)
            {
                EraseCells(_cols - 1, _cols, _cursorY);
                _cursorX = 0;
                LineFeed();
            }
            else if (_cols == 1)
            {
                return;
            }
            else
            {
                _cursorX = _cols - 2;
            }
        }

        if (_insertMode)
            InsertCharacters(width);
        _lastPrintedRune = rune;
        TerminalCell[] line = _lines[_cursorY];
        // 覆盖边界检查：
        // 1) 新字符落在旧宽字符的尾随占位格上时，把其头格清为空；
        // 2) 新字符落在旧宽字符头格上时，把其右侧尾随占位格清为空；
        // 注意不能仅因左侧格是 trailing 就清除，那属于前一个宽字符的正常占位。
        if (line[_cursorX].IsWideTrailing)
        {
            line[_cursorX] = MakeBlank();
            if (_cursorX > 0)
            {
                TerminalCell prev = line[_cursorX - 1];
                if (!prev.IsWideTrailing && GetRuneWidth(prev.Rune) == 2)
                {
                    prev.Rune = new Rune(' ');
                    line[_cursorX - 1] = prev;
                }
            }
        }
        else if (_cursorX + 1 < _cols && line[_cursorX + 1].IsWideTrailing && GetRuneWidth(line[_cursorX].Rune) == 2)
        {
            line[_cursorX + 1] = MakeBlank();
        }
        // 新宽字符的尾随格落在 _cursorX+1：若其右侧是旧宽字符的尾随占位，说明 _cursorX+1 是旧宽字符头格，清掉尾部。
        if (width == 2 && _cursorX + 2 < _cols && line[_cursorX + 2].IsWideTrailing)
        {
            line[_cursorX + 2] = MakeBlank();
        }

        var cell = _pen;
        cell.Rune = rune;
        cell.IsWideTrailing = false;
        line[_cursorX] = cell;
        if (width == 2)
        {
            var trail = cell;
            trail.Rune = new Rune(' ');
            trail.IsWideTrailing = true;
            line[_cursorX + 1] = trail;
        }

        int advance = _cursorX + width;
        if (advance >= _cols)
        {
            if (_autoWrap)
            {
                // 延迟换行：光标停在最后一列等待下一个字符。
                _cursorX = _cols - 1;
                _wrapPending = true;
            }
            else
            {
                _cursorX = _cols - 1;
            }
        }
        else
        {
            _cursorX = advance;
        }
    }

    private static int GetRuneWidth(Rune rune)
    {
        int cp = rune.Value;
        if (cp < 0x20) return 0;
        if (cp < 0x7F) return 1;
        if (cp < 0xA0) return 0;
        if (cp == 0xAD) return 1;
        if ((cp >= 0x1160 && cp <= 0x11FF) ||
            (cp >= 0x200B && cp <= 0x200F) ||
            (cp >= 0x202A && cp <= 0x202E) ||
            (cp >= 0x2060 && cp <= 0x2064) ||
            (cp >= 0xFE00 && cp <= 0xFE0F) ||
            cp == 0xFEFF)
            return 0;
        if ((cp >= 0xFF01 && cp <= 0xFF60) ||
            (cp >= 0x1F000 && cp <= 0x1FAFF) ||
            (cp >= 0x20000 && cp <= 0x3FFFD))
            return 2;
        return IsWideCodePoint(cp) ? 2 : 1;
    }

    private static bool IsWideCodePoint(int cp) =>
        (cp >= 0x1100 && cp <= 0x115F) ||
        (cp >= 0x2E80 && cp <= 0x303E) ||
        (cp >= 0x3041 && cp <= 0x33FF) ||
        (cp >= 0x3400 && cp <= 0x4DBF) ||
        (cp >= 0x4E00 && cp <= 0x9FFF) ||
        (cp >= 0xA000 && cp <= 0xA4CF) ||
        (cp >= 0xAC00 && cp <= 0xD7A3) ||
        (cp >= 0xF900 && cp <= 0xFAFF) ||
        (cp >= 0xFE10 && cp <= 0xFE19) ||
        (cp >= 0xFE30 && cp <= 0xFE6F) ||
        (cp >= 0xFFE0 && cp <= 0xFFE6);

    /// <summary>单字节状态机入口（处理控制字符与 ANSI 序列）。</summary>
    private void ProcessByte(byte b)
    {
        // 状态机按当前状态分派后再处理 0x1B：OSC/DCS 字符串里遇到 ESC 必须先结束字符串并打上 _oscEsc/_dcsEsc，
        // 否则会被当成从 Ground 直接进入 Escape，后续 '\' 无法识别为 ST。
        switch (_state)
        {
            case ParserState.Ground:
                if (b == 0x1B) { _state = ParserState.Escape; _prefix = '\0'; _intermediate = '\0'; return; }
                if (b == 0x00) return;
                if (b == 0x07) return; // BEL
                if (b == 0x08) { _cursorX = Math.Max(0, _cursorX - 1); _wrapPending = false; return; }
                if (b == 0x09) { TabForward(1); return; }
                if (b == 0x0A || b == 0x0B || b == 0x0C) { LineFeed(); return; }
                if (b == 0x0D) { _cursorX = 0; _wrapPending = false; return; }
                if (b == 0x0E || b == 0x0F) return; // SO/SI：忽略字符集切换
                if (b < 0x20) return;
                if (b < 0x7F) { PutRune(_charset == CharsetState.Ascii ? new Rune(DecGraphics(b)) : new Rune(b)); return; }
                if (b == 0x7F) return;
                PutRune(Rune.ReplacementChar);
                return;

            case ParserState.Escape:
                if (b == 0x1B) { _prefix = '\0'; _intermediate = '\0'; return; }
                if (_oscEsc || _dcsEsc)
                {
                    // OSC/DCS 后的 ESC：若下一字节是 '\' 则为 ST 结束字符串，否则继续按 ESC 序列解析。
                    _oscEsc = false;
                    _dcsEsc = false;
                    if (b == '\\')
                    {
                        // ST 同时结束 OSC 与 DCS，回到 Ground。
                        _state = ParserState.Ground;
                        return;
                    }
                }
                if (b == '[')
                {
                    ResetParams();
                    _state = ParserState.CsiEntry;
                    return;
                }
                if (b == ']')
                {
                    _stringBuffer.Clear();
                    _state = ParserState.OscString;
                    return;
                }
                if (b == 'P') { _state = ParserState.DcsEntry; ResetParams(); return; }
                if (b == 'X' || b == '^' || b == '_') { _state = ParserState.SosPmApcString; return; }
                if (b >= 0x20 && b <= 0x2F)
                {
                    _intermediate = (char)b;
                    _state = ParserState.EscapeIntermediate;
                    return;
                }
                HandleEsc(b);
                _state = ParserState.Ground;
                return;

            case ParserState.EscapeIntermediate:
                if (b == 0x1B) { _state = ParserState.Escape; _prefix = '\0'; _intermediate = '\0'; return; }
                if (b >= 0x20 && b <= 0x2F)
                {
                    _intermediate = (char)b;
                    return;
                }
                HandleEscIntermediate(_intermediate, b);
                _state = ParserState.Ground;
                return;

            case ParserState.CsiEntry:
            case ParserState.CsiParam:
                ProcessCsiByte(b);
                return;

            case ParserState.CsiIntermediate:
                ProcessCsiIntermediate(b);
                return;

            case ParserState.CsiIgnore:
                if (b >= 0x40 && b <= 0x7E)
                    _state = ParserState.Ground;
                return;

            case ParserState.OscString:
                if (b == 0x1B)
                {
                    // 遇到 ESC 表示 OSC 字符串到此结束；后续字节在 Escape 状态处理。
                    HandleOsc();
                    _state = ParserState.Escape;
                    _prefix = '\0';
                    _intermediate = '\0';
                    _oscEsc = true;
                    _dcsEsc = false;
                    return;
                }
                if (b == 0x07)
                {
                    HandleOsc();
                    _state = ParserState.Ground;
                    return;
                }
                if (b == 0x18 || b == 0x1A)
                {
                    _state = ParserState.Ground;
                    return;
                }
                if (_stringBuffer.Length < 4096)
                    _stringBuffer.Append((char)b);
                return;

            case ParserState.DcsEntry:
            case ParserState.DcsParam:
                if (b == 0x1B) { _dcsEsc = true; _state = ParserState.Escape; return; }
                if (b >= 0x30 && b <= 0x3F)
                {
                    _state = ParserState.DcsParam;
                    return;
                }
                if (b >= 0x20 && b <= 0x2F)
                {
                    _state = ParserState.DcsIntermediate;
                    return;
                }
                if (b >= 0x40 && b <= 0x7E)
                {
                    _state = ParserState.DcsPassthrough;
                    return;
                }
                return;

            case ParserState.DcsIntermediate:
                if (b >= 0x20 && b <= 0x2F) return;
                if (b == 0x1B) { _dcsEsc = true; _state = ParserState.Escape; return; }
                if (b >= 0x40 && b <= 0x7E) { _state = ParserState.DcsPassthrough; return; }
                return;

            case ParserState.DcsIgnore:
            case ParserState.SosPmApcString:
                if (b == 0x1B) { _dcsEsc = true; _state = ParserState.Escape; }
                return;

            case ParserState.DcsPassthrough:
                if (b == 0x1B) { _dcsEsc = true; _state = ParserState.Escape; return; }
                if (b >= 0x20 || b == 0x09 || b == 0x0D || b == 0x0A) return;
                return;
        }
    }

    private bool _oscEsc;
    private bool _dcsEsc;

    private void ResetParams()
    {
        _paramCount = 0;
        _currentParam = 0;
        _currentParamHasValue = false;
        _subParam = false;
        _prefix = '\0';
        _intermediate = '\0';
    }

    private void PushCurrentParam()
    {
        if (_paramCount < _params.Length)
            _params[_paramCount++] = _currentParamHasValue ? _currentParam : 0;
        _currentParam = 0;
        _currentParamHasValue = false;
        // ':' 之后的分隔符不再把后续冒号当作子参数分隔，而是与 ';' 等价（未带子参数的 SGR）。
        _subParam = false;
    }

    private void ProcessCsiByte(byte b)
    {
        if (b == 0x1B) { _state = ParserState.Escape; _prefix = '\0'; _intermediate = '\0'; return; }
        if (b >= '0' && b <= '9')
        {
            if (!_subParam)
            {
                _currentParam = Math.Min(9999, _currentParam * 10 + (b - '0'));
                _currentParamHasValue = true;
            }
            _state = ParserState.CsiParam;
            return;
        }
        if (b == ';')
        {
            PushCurrentParam();
            _state = ParserState.CsiParam;
            return;
        }
        if (b == ':')
        {
            // SGR 冒号子参数（如 38:2::r:g:b、4:3）：每个冒号等价于一个分隔符，空子参数记 0。
            PushCurrentParam();
            _state = ParserState.CsiParam;
            return;
        }
        if (b >= 0x3C && b <= 0x3F) // < = > ?
        {
            _prefix = (char)b;
            _state = ParserState.CsiParam;
            return;
        }
        if (b >= 0x20 && b <= 0x2F)
        {
            _intermediate = (char)b;
            _state = ParserState.CsiIntermediate;
            return;
        }
        if (b >= 0x40 && b <= 0x7E)
        {
            PushCurrentParam();
            HandleCsi((char)b);
            _state = ParserState.Ground;
            return;
        }
        if (b >= 0x18 && b <= 0x1A)
        {
            _state = ParserState.Ground;
            return;
        }
        // 其他字节：进入忽略直到终止符。
        _state = ParserState.CsiIgnore;
    }

    private void ProcessCsiIntermediate(byte b)
    {
        if (b == 0x1B) { _state = ParserState.Escape; _prefix = '\0'; _intermediate = '\0'; return; }
        if (b >= 0x20 && b <= 0x2F)
        {
            _intermediate = (char)b;
            return;
        }
        if (b >= 0x40 && b <= 0x7E)
        {
            PushCurrentParam();
            HandleCsi((char)b);
            _state = ParserState.Ground;
            return;
        }
        if (b >= 0x30 && b <= 0x3F)
        {
            _state = ParserState.CsiIgnore;
        }
    }

    private void HandleDcsEscape(byte b)
    {
        // DCS 以 ST（ESC \）结束：ESC 之后是 '\' 时回到 Ground；否则当作转义序列交给 HandleEsc。
        if (b == '\\') { _state = ParserState.Ground; return; }
        HandleEsc(b);
    }

    private void TabForward(int count)
    {
        _wrapPending = false;
        for (int i = 0; i < count; i++)
        {
            _cursorX = Math.Min(_cols - 1, (_cursorX / 8 + 1) * 8);
        }
    }

    private void TabBackward(int count)
    {
        _wrapPending = false;
        for (int i = 0; i < count; i++)
        {
            int stop = _cursorX == 0 ? 0 : ((_cursorX - 1) / 8) * 8;
            _cursorX = Math.Max(0, stop);
        }
    }

    private void HandleEsc(byte b)
    {
        switch ((char)b)
        {
            case '7': SaveCursor(); break;
            case '8': RestoreCursor(); break;
            case 'D': LineFeed(); break;
            case 'E': _cursorX = 0; LineFeed(); break;
            case 'M': ReverseIndex(); break;
            case 'H': return;
            case 'c': FullReset(); break;
            case '=': break; // DECKPAM
            case '>': break; // DECKPNM
            case '\\': break; // ST
            case 'n': break; // LS2
            case 'o': break; // LS3
            default: break;
        }
    }

    private void HandleEscIntermediate(char intermediate, byte b)
    {
        if (intermediate == '(' || intermediate == ')' || intermediate == '*' || intermediate == '+')
        {
            // 仅跟踪 G0/G1 是否为 DEC 特殊图形字符集（ESC ( 0 / ESC ) 0）。
            if (intermediate == '(' || intermediate == ')')
                _charset = b == '0' ? CharsetState.Ascii : CharsetState.Utf8;
            return;
        }
        if (intermediate == '#' && b == '8')
        {
            // DECALN：填充 E。
            for (int y = 0; y < _rows; y++)
            {
                TerminalCell[] line = _lines[y];
                var cell = _pen;
                cell.Rune = new Rune('E');
                line.AsSpan().Fill(cell);
            }
            _cursorX = 0;
            _cursorY = 0;
            return;
        }
    }

    private static char DecGraphics(byte b)
    {
        if (b < 0x60 || b > 0x7E) return (char)b;
        const string map = "◆▒␉␌␍␊°±␤␋┘┐┌└┼⎺⎻─⎼⎽├┤┴┬│≤≥";
        return map[b - 0x60];
    }

    private void HandleOsc()
    {
        if (_stringBuffer.Length == 0) { return; }
        string content = _stringBuffer.ToString();
        _stringBuffer.Clear();
        int sep = content.IndexOf(';');
        string command = sep < 0 ? content : content[..sep];
        string payload = sep < 0 ? string.Empty : content[(sep + 1)..];
        switch (command)
        {
            case "0":
            case "2":
                _title = payload; // OSC 0/2 设置窗口标题
                break;
            case "1":
                if (!string.IsNullOrEmpty(payload)) _title = payload;
                break;
            case "7":
                _hypertext = payload.Length == 0 ? null : payload;
                break;
            case "8":
                if (payload.Split(';', 2) is { Length: 2 } parts)
                    _hypertext = string.IsNullOrEmpty(parts[1]) ? null : parts[1];
                break;
            case "4":
                // OSC 4 ; idx ; spec —— 颜色查询/设置，忽略。
                break;
            default:
                break;
        }
    }

    private static int ReadParam(int[] pars, int index, int fallback)
    {
        if (index >= pars.Length) return fallback;
        return pars[index] == 0 ? fallback : pars[index];
    }

    private void HandleCsi(char final)
    {
        int[] p = _params;
        int n = _paramCount;
        int P(int i, int fallback = 1) => i < n && p[i] != 0 ? p[i] : fallback;
        // 位置参数与数量参数：缺省或 0 时取默认值；位置参数允许 1 且要减 1。
        int F(int i) => i < n ? p[i] : 0;

        switch (final)
        {
            case 'A': MoveCursor(0, -P(0)); break;
            case 'B': MoveCursor(0, P(0)); break;
            case 'C': MoveCursor(P(0), 0); break;
            case 'D': MoveCursor(-P(0), 0); break;
            case 'E': _cursorX = 0; MoveCursor(0, P(0)); break;
            case 'F': _cursorX = 0; MoveCursor(0, -P(0)); break;
            case 'G':
            case '`': _cursorX = Math.Clamp(P(0, 1) - 1, 0, _cols - 1); _wrapPending = false; break;
            case 'd': SetCursor(_cursorX, P(0, 1) - 1); break;
            case 'H':
            case 'f': MoveCursorRaw(P(1, 1) - 1, P(0, 1) - 1); break;
            case 'J': EraseDisplay(F(0)); break;
            case 'K': EraseLine(F(0)); break;
            case 'L': InsertLines(P(0)); break;
            case 'M': DeleteLines(P(0)); break;
            case 'P': DeleteCharacters(P(0)); break;
            case '@': InsertCharacters(P(0)); break;
            case 'X': EraseCells(_cursorX, _cursorX + P(0), _cursorY); _wrapPending = false; break;
            case 'S': ScrollDown(P(0)); break;
            case 'T': ScrollUp(P(0)); break;
            case 'm':
                if (_prefix == '>') break; // xterm modifyKeys，忽略
                ApplySgr();
                break;
            case 'r':
                if (_prefix == '?') break; // DECSTBM 私有变体，忽略
                SetScrollRegion(P(0, 1), P(1, _rows));
                break;
            case 's':
                if (n == 0) SaveCursor();
                break;
            case 'u':
                if (_prefix == '\0') RestoreCursor();
                break;
            case 'h':
                SetMode(true);
                break;
            case 'l':
                SetMode(false);
                break;
            case 'n':
                if (_prefix == '\0') { /* DSR 查询，暂时不回应 */ }
                break;
            case 'c':
                if (_prefix == '\0') { /* DA */ }
                break;
            case 'g':
                break;
            case 't':
                break;
            case 'q':
                if (_intermediate == ' ') break; // DECSCUSR 光标形状，忽略
                break;
            case 'b':
                if (_prefix == '\0')
                {
                    // REP：重复上一个字符。
                    Rune last = _lastPrintedRune;
                    if (last.Value != 0)
                    {
                        int repeat = Math.Min(P(0), 4096);
                        for (int i = 0; i < repeat; i++) PutRune(last);
                    }
                }
                break;
            default:
                break;
        }
    }

    private Rune _lastPrintedRune;

    private void MoveCursorRaw(int x, int y)
    {
        _cursorX = Math.Clamp(x, 0, _cols - 1);
        _cursorY = _originMode ? Math.Clamp(y + _top, _top, _bottom) : Math.Clamp(y, 0, _rows - 1);
        _wrapPending = false;
    }

    private void SetMode(bool set)
    {
        if (_prefix == '?')
        {
            for (int i = 0; i < _paramCount; i++)
            {
                switch (_params[i])
                {
                    case 1: _applicationCursorKeys = set; break;
                    case 7: _autoWrap = set; break;
                    case 25: _cursorVisible = set; break;
                    case 47:
                        if (set) EnterAlternateScreen(true); else ExitAlternateScreen();
                        break;
                    case 1047:
                        if (set) EnterAlternateScreen(true); else ExitAlternateScreen();
                        break;
                    case 1048:
                        if (set) SaveCursor(); else RestoreCursor();
                        break;
                    case 1049:
                        if (set) { SaveCursor(); EnterAlternateScreen(true); }
                        else { ExitAlternateScreen(); RestoreCursor(); }
                        break;
                    case 2004: _bracketedPaste = set; break;
                    default: break;
                }
            }
            return;
        }
        if (_prefix == '\0')
        {
            for (int i = 0; i < _paramCount; i++)
            {
                switch (_params[i])
                {
                    case 4: _insertMode = set; break;
                    default: break;
                }
            }
        }
    }

    private bool _insertMode;

    private void ApplySgr()
    {
        int[] p = _params;
        CollectSubParams();
        int n = _paramCount;
        if (n == 0 || (n == 1 && p[0] == 0))
        {
            ResetPen();
            return;
        }
        for (int i = 0; i < n; i++)
        {
            int code = p[i];
            switch (code)
            {
                case 0: ResetPen(); break;
                case 1: _pen.Attributes |= TerminalAttributes.Bold; break;
                case 2: _pen.Attributes |= TerminalAttributes.Dim; break;
                case 3: _pen.Attributes |= TerminalAttributes.Italic; break;
                case 4:
                    // 4:0 关闭下划线，4:1..4:5 其他下划线样式统一按 Underline 处理；后续子参数槽一并跳过。
                    if (i + 1 < n && p[i + 1] == 0)
                        _pen.Attributes &= ~TerminalAttributes.Underline;
                    else
                        _pen.Attributes |= TerminalAttributes.Underline;
                    break;
                case 5:
                case 6: _pen.Attributes |= TerminalAttributes.Blink; break;
                case 7: _pen.Attributes |= TerminalAttributes.Inverse; break;
                case 8: _pen.Attributes |= TerminalAttributes.Invisible; break;
                case 9: _pen.Attributes |= TerminalAttributes.Strike; break;
                case 22: _pen.Attributes &= ~(TerminalAttributes.Bold | TerminalAttributes.Dim); break;
                case 21: _pen.Attributes &= ~TerminalAttributes.Bold; break; // 双下划线/粗体关闭按常见终端兼容处理
                case 23: _pen.Attributes &= ~TerminalAttributes.Italic; break;
                case 24: _pen.Attributes &= ~TerminalAttributes.Underline; break;
                case 25: _pen.Attributes &= ~TerminalAttributes.Blink; break;
                case 27: _pen.Attributes &= ~TerminalAttributes.Inverse; break;
                case 28: _pen.Attributes &= ~TerminalAttributes.Invisible; break;
                case 29: _pen.Attributes &= ~TerminalAttributes.Strike; break;
                case 39: _pen.Foreground = DefaultForeground; break;
                case 49: _pen.Background = DefaultBackground; break;
                case >= 30 and <= 37: _pen.Foreground = code - 30; break;
                case >= 40 and <= 47: _pen.Background = code - 40; break;
                case >= 90 and <= 97: _pen.Foreground = 8 + code - 90; break;
                case >= 100 and <= 107: _pen.Background = 8 + code - 100; break;
                case 38:
                case 48:
                    // 分号形式 38;2;r;g;b 为 5 个槽；冒号形式 38:2::r:g:b 为 6 个槽（多一个颜色空间槽）。
                    // 在 2 模式且剩余槽恰为 6 时按冒号带空槽形式解析。
                    bool colonStyle = i + 6 == n && p[i + 1] == 2;
                    i = ApplyExtendedColor(p, n, i, code == 38, colonStyle);
                    break;
                default: break;
            }
        }
    }

    private void CollectSubParams()
    {
        // 保留方法以标记 ITU T.416 子参数语义：词法阶段已把冒号子参数展开到 _params（空槽记 0），
        // 例如 38:2::r:g:b → [38,2,0,r,g,b]、4:3 → [4,3]，此处无需额外处理。
    }

    /// <summary>解析 38/48 扩展色：支持 5;n 与 2;r;g;b 以及 2::r:g:b 的冒号形式。</summary>
    private int ApplyExtendedColor(int[] p, int n, int i, bool foreground, bool colonColorSpace)
    {
        if (i + 1 >= n) return n;
        int mode = p[i + 1];
        if (mode == 5)
        {
            if (i + 2 >= n) return n;
            int idx = p[i + 2];
            int color = idx >= 0 && idx <= 255 ? idx : 0;
            if (foreground) _pen.Foreground = color; else _pen.Background = color;
            return i + 2;
        }
        if (mode == 2)
        {
            int baseIndex = colonColorSpace ? i + 3 : i + 2; // 冒号形式跳过颜色空间槽
            if (baseIndex + 2 >= n) return n;
            int r = Math.Clamp(p[baseIndex], 0, 255);
            int g = Math.Clamp(p[baseIndex + 1], 0, 255);
            int b = Math.Clamp(p[baseIndex + 2], 0, 255);
            int rgb = (r << 16) | (g << 8) | b;
            if (foreground) _pen.Foreground = 0x1000000 | rgb; else _pen.Background = 0x1000000 | rgb;
            return baseIndex + 2;
        }
        return i + 1;
    }
}
