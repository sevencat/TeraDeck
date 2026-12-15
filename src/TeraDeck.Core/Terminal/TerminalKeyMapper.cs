using System.Text;

namespace TeraDeck.Core.Terminal;

/// <summary>与 UI 框架无关的按键名（由 App 层 KeyEvent 映射）。</summary>
public enum TerminalKey
{
    Unknown,
    Character,
    Enter,
    Tab,
    Backspace,
    Escape,
    Delete,
    Insert,
    Home,
    End,
    PageUp,
    PageDown,
    ArrowUp,
    ArrowDown,
    ArrowLeft,
    ArrowRight,
    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
}

[Flags]
public enum TerminalKeyModifiers
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
}

/// <summary>按键 → PTY 输入字节映射（§5.3：映射在 Core 层，App 层只做事件翻译）。</summary>
public static class TerminalKeyMapper
{
    public static byte[] Map(TerminalKey key, string? text, TerminalKeyModifiers modifiers, bool applicationCursorKeys = false, bool control = false, bool alt = false, bool shift = false)
    {
        if (modifiers == TerminalKeyModifiers.None && !control && !alt && !shift)
            modifiers = TerminalKeyModifiers.None;
        if (control) modifiers |= TerminalKeyModifiers.Control;
        if (alt) modifiers |= TerminalKeyModifiers.Alt;
        if (shift) modifiers |= TerminalKeyModifiers.Shift;

        bool ctrl = (modifiers & TerminalKeyModifiers.Control) != 0;
        bool altMod = (modifiers & TerminalKeyModifiers.Alt) != 0;

        bool shiftFlag = (modifiers & TerminalKeyModifiers.Shift) != 0;
        switch (key)
        {
            case TerminalKey.Character:
                return MapCharacter(text, ctrl, altMod);
            case TerminalKey.Enter:
                return [(byte)'\r'];
            case TerminalKey.Tab:
                return shiftFlag ? "\u001b[Z"u8.ToArray() : [(byte)'\t'];
            case TerminalKey.Backspace:
                // Ctrl+Backspace 常见约定为 0x1F（xterm 风格为 0x08，Windows Terminal 为 0x7F）。
                return ctrl ? [(byte)0x1F] : [(byte)0x7F];
            case TerminalKey.Escape:
                return [(byte)0x1B];
            case TerminalKey.Delete:
                return "\u001b[3~"u8.ToArray();
            case TerminalKey.Insert:
                return "\u001b[2~"u8.ToArray();
            case TerminalKey.Home:
                return "\u001b[H"u8.ToArray();
            case TerminalKey.End:
                return "\u001b[F"u8.ToArray();
            case TerminalKey.PageUp:
                return "\u001b[5~"u8.ToArray();
            case TerminalKey.PageDown:
                return "\u001b[6~"u8.ToArray();
            case TerminalKey.ArrowUp:
            {
                string seq = ModifiedCursor('A', modifiers, applicationCursorKeys);
                return Encoding.ASCII.GetBytes(seq);
            }
            case TerminalKey.ArrowDown:
                return Encoding.ASCII.GetBytes(ModifiedCursor('B', modifiers, applicationCursorKeys));
            case TerminalKey.ArrowRight:
                return Encoding.ASCII.GetBytes(ModifiedCursor('C', modifiers, applicationCursorKeys));
            case TerminalKey.ArrowLeft:
                return Encoding.ASCII.GetBytes(ModifiedCursor('D', modifiers, applicationCursorKeys));
            case TerminalKey.F1: return "\u001bOP"u8.ToArray();
            case TerminalKey.F2: return "\u001bOQ"u8.ToArray();
            case TerminalKey.F3: return "\u001bOR"u8.ToArray();
            case TerminalKey.F4: return "\u001bOS"u8.ToArray();
            case TerminalKey.F5: return "\u001b[15~"u8.ToArray();
            case TerminalKey.F6: return "\u001b[17~"u8.ToArray();
            case TerminalKey.F7: return "\u001b[18~"u8.ToArray();
            case TerminalKey.F8: return "\u001b[19~"u8.ToArray();
            case TerminalKey.F9: return "\u001b[20~"u8.ToArray();
            case TerminalKey.F10: return "\u001b[21~"u8.ToArray();
            case TerminalKey.F11: return "\u001b[23~"u8.ToArray();
            case TerminalKey.F12: return "\u001b[24~"u8.ToArray();
            default:
                return Array.Empty<byte>();
        }
    }

    private static string ModifiedCursor(char final, TerminalKeyModifiers modifiers, bool application)
    {
        if (modifiers == TerminalKeyModifiers.None)
            return application ? $"\u001bO{final}" : $"\u001b[{final}";
        // xterm 修饰参数：1 + Shift(1) + Alt(2) + Ctrl(4)，与枚举位值 Shift=1/Control=2/Alt=4 不同，需重映射。
        int param = 1;
        if ((modifiers & TerminalKeyModifiers.Shift) != 0) param += 1;
        if ((modifiers & TerminalKeyModifiers.Alt) != 0) param += 2;
        if ((modifiers & TerminalKeyModifiers.Control) != 0) param += 4;
        return $"\u001b[1;{param}{final}";
    }

    private static byte[] MapCharacter(string? text, bool ctrl, bool alt)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<byte>();
        if (ctrl)
        {
            char c = char.ToUpperInvariant(text[0]);
            if (c >= 'A' && c <= 'Z')
            {
                byte b = (byte)(c - 'A' + 1);
                if (alt) return new byte[] { 0x1B, b };
                return new[] { b };
            }
            switch (text[0])
            {
                case ' ':
                case '@':
                case '2': return alt ? new byte[] { 0x1B, 0x00 } : new byte[] { 0x00 };
                case '[':
                case '3': return alt ? new byte[] { 0x1B, 0x1B } : new byte[] { 0x1B };
                case '\\':
                case '4': return alt ? new byte[] { 0x1B, 0x1C } : new byte[] { 0x1C };
                case ']':
                case '5': return alt ? new byte[] { 0x1B, 0x1D } : new byte[] { 0x1D };
                case '^':
                case '6': return alt ? new byte[] { 0x1B, 0x1E } : new byte[] { 0x1E };
                case '_':
                case '-':
                case '7':
                case '8': return alt ? new byte[] { 0x1B, 0x1F } : new byte[] { 0x1F };
            }
        }
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        if (alt)
        {
            byte[] result = new byte[utf8.Length + 1];
            result[0] = 0x1B;
            utf8.CopyTo(result, 1);
            return result;
        }
        return utf8;
    }

    /// <summary>包装 bracketed paste 序列（终端的模式由模拟器告知）。</summary>
    public static byte[] WrapPaste(ReadOnlySpan<byte> text, bool bracketedPaste)
    {
        if (!bracketedPaste) return text.ToArray();
        byte[] start = "\u001b[200~"u8.ToArray();
        byte[] end = "\u001b[201~"u8.ToArray();
        byte[] result = new byte[start.Length + text.Length + end.Length];
        start.CopyTo(result, 0);
        text.CopyTo(result.AsSpan(start.Length));
        end.CopyTo(result.AsSpan(start.Length + text.Length));
        return result;
    }
}
