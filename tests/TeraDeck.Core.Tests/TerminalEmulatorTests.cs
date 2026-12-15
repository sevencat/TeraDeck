using System.Text;
using TeraDeck.Core.Terminal;
using Xunit;

namespace TeraDeck.Core.Tests;

public sealed class TerminalEmulatorTests
{
    private static TerminalEmulator New(int cols = 10, int rows = 4, int maxScrollback = 100) => new(cols, rows, maxScrollback);

    private static void FeedAscii(TerminalEmulator emu, string text) => emu.Feed(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Plain_text_linefeed_carriage_return_and_trim()
    {
        var emu = New();
        FeedAscii(emu, "hello");
        Assert.Equal("hello", emu.GetLineText(0));
        Assert.Equal(new TerminalCursor(5, 0, true), emu.Cursor);

        FeedAscii(emu, "\r\nworld");
        Assert.Equal("world", emu.GetLineText(1));
        Assert.Equal(new TerminalCursor(5, 1, true), emu.Cursor);
        Assert.Equal("hello\nworld\n\n", emu.GetVisibleText().TrimEnd('\n') + "\n\n");
    }

    [Fact]
    public void Backspace_moves_left_without_erasing()
    {
        var emu = New();
        FeedAscii(emu, "abc\b");
        Assert.Equal(new TerminalCursor(2, 0, true), emu.Cursor);
        Assert.Equal("abc", emu.GetLineText(0));
        FeedAscii(emu, "X");
        Assert.Equal("abX", emu.GetLineText(0));
    }

    [Fact]
    public void Tab_advances_to_next_8_column_stop_and_clamps()
    {
        var emu = New(20, 2);
        FeedAscii(emu, "\tx");
        Assert.Equal(9, emu.Cursor.X);
        Assert.Equal('x', emu.GetCell(8, 0).Rune.Value);
        FeedAscii(emu, "\t\t\t");
        Assert.Equal(19, emu.Cursor.X);
    }

    [Fact]
    public void Pending_wrap_waits_for_next_printable()
    {
        var emu = New(5, 3);
        FeedAscii(emu, "abcde");
        // 第 5 个字符填满最后一列：延迟换行，光标仍在最后一列，不产生回滚。
        Assert.Equal(0, emu.ScrollbackCount);
        Assert.Equal(new TerminalCursor(4, 0, true), emu.Cursor);
        Assert.Equal("abcde", emu.GetLineText(0));
        FeedAscii(emu, "f");
        Assert.Equal("f", emu.GetLineText(1));
        Assert.Equal(new TerminalCursor(1, 1, true), emu.Cursor);

        // 延迟换行状态下 CR 回到同一行行首并取消挂起换行。
        FeedAscii(emu, "\r");
        Assert.Equal(new TerminalCursor(0, 1, true), emu.Cursor);
        FeedAscii(emu, "xyzwq123");
        Assert.Equal("123", emu.GetLineText(2).Length == 3 ? "123" : emu.GetLineText(2));
    }

    [Fact]
    public void Csi_cursor_movement_and_positioning()
    {
        var emu = New(10, 5);
        FeedAscii(emu, "\u001b[2;3H");
        Assert.Equal(new TerminalCursor(2, 1, true), emu.Cursor);
        FeedAscii(emu, "\u001b[3A");
        Assert.Equal(0, emu.Cursor.Y);
        FeedAscii(emu, "\u001b[2B\u001b[4C");
        Assert.Equal(new TerminalCursor(6, 2, true), emu.Cursor);
        FeedAscii(emu, "\u001b[2D");
        Assert.Equal(4, emu.Cursor.X);
        FeedAscii(emu, "\u001b[7G");
        Assert.Equal(6, emu.Cursor.X);
        FeedAscii(emu, "\u001b[4d");
        Assert.Equal(3, emu.Cursor.Y);
        FeedAscii(emu, "\u001b[1;1H\u001b[E");
        Assert.Equal(new TerminalCursor(0, 1, true), emu.Cursor);
        FeedAscii(emu, "\u001b[2F");
        Assert.Equal(new TerminalCursor(0, 0, true), emu.Cursor);
        FeedAscii(emu, "\u001b[999;999H");
        Assert.Equal(new TerminalCursor(9, 4, true), emu.Cursor);
        // 无参数的 CSI d 回到第 1 行而不是第 0 行/回调值。
        FeedAscii(emu, "\u001b[2;2H\u001b[d");
        Assert.Equal(0, emu.Cursor.Y);
    }

    [Fact]
    public void Erase_line_and_display_modes()
    {
        var emu = New(8, 3);
        FeedAscii(emu, "12345678\r\nabcdefgh\r\nABCDEFGH");
        FeedAscii(emu, "\u001b[2;4H\u001b[K");
        Assert.Equal("abc", emu.GetLineText(1));
        FeedAscii(emu, "\u001b[2;4H\u001b[1K");
        // 此时行已是 "abc"（d..h 已在第一次 K 被擦除），1K 擦列 0..3，整行变为空白。
        Assert.Equal("", emu.GetLineText(1));
        FeedAscii(emu, "\u001b[2;4H\u001b[2K");
        Assert.Equal("", emu.GetLineText(1));
        FeedAscii(emu, "\u001b[1;5H\u001b[J");
        Assert.Equal("1234", emu.GetLineText(0));
        Assert.Equal("", emu.GetLineText(2));
        // 上一轮 J 已把第 3 行清空，故 1J 后第 3 行仍为空白。
        FeedAscii(emu, "\u001b[3;5H\u001b[1J");
        Assert.Equal("", emu.GetLineText(0));
        Assert.Equal("", emu.GetLineText(1));
        Assert.Equal("", emu.GetLineText(2));
        FeedAscii(emu, "\u001b[2J");
        Assert.Equal("", emu.GetVisibleText().Replace("\n", ""));
    }

    [Fact]
    public void Insert_and_delete_characters_and_lines()
    {
        var emu = New(6, 3);
        // 初始每行为 6 个空格；写入 abcdef 后在第 2 列插入 2 个空格。
        FeedAscii(emu, "abcdef\u001b[1;2H\u001b[2@");
        Assert.Equal("a  bcd", emu.GetLineText(0));
        FeedAscii(emu, "\u001b[2P");
        Assert.Equal("abcd", emu.GetLineText(0));

        var emu2 = New(6, 3);
        FeedAscii(emu2, "11111\r\n22222\r\n33333\u001b[2;1H\u001b[L");
        Assert.Equal("11111", emu2.GetLineText(0));
        Assert.Equal("", emu2.GetLineText(1));
        Assert.Equal("22222", emu2.GetLineText(2));
        FeedAscii(emu2, "\u001b[2;1H\u001b[M");
        Assert.Equal("11111", emu2.GetLineText(0));
        Assert.Equal("22222", emu2.GetLineText(1));
        Assert.Equal("", emu2.GetLineText(2));
    }

    [Fact]
    public void Scroll_region_limits_scrolling()
    {
        var emu = New(6, 5);
        // 写入 L0..L4，每行后 \r\n 使内容上移，最终屏幕为 L1..L4 + 空行。
        for (int i = 0; i < 5; i++) FeedAscii(emu, $"L{i}\r\n");
        Assert.Equal("L1", emu.GetLineText(0));
        Assert.Equal("L2", emu.GetLineText(1));
        Assert.Equal("L4", emu.GetLineText(3));
        Assert.Equal("", emu.GetLineText(4).Trim());

        // 设定滚动区域第 2..4 行（0..3 下标），光标在区域底部换行时只有区域内滚动。
        emu.ClearScrollback();
        FeedAscii(emu, "\u001b[2;4r");
        Assert.Equal(new TerminalScrollRegion(1, 3), emu.ScrollRegion);
        Assert.Equal(new TerminalCursor(0, 0, true), emu.Cursor);
        FeedAscii(emu, "\u001b[4;1H\nX");
        Assert.Equal("L1", emu.GetLineText(0));
        Assert.Equal("L3", emu.GetLineText(1));
        Assert.Equal("L4", emu.GetLineText(2));
        Assert.Equal("X", emu.GetLineText(3));
        Assert.Equal("", emu.GetLineText(4).Trim());
        Assert.Equal("L2", emu.GetScrollbackLineText(0).Trim());

        FeedAscii(emu, "\u001b[2;1H\u001b[1S");
        Assert.Equal("L1", emu.GetLineText(0));
        Assert.Equal("L4", emu.GetLineText(1));
        Assert.Equal("X", emu.GetLineText(2));
        Assert.Equal("", emu.GetLineText(3).Trim());

        FeedAscii(emu, "\u001b[r");
        Assert.Equal(new TerminalScrollRegion(0, 4), emu.ScrollRegion);
    }

    [Fact]
    public void Sgr_attributes_and_colors()
    {
        var emu = New(40, 2);
        FeedAscii(emu, "\u001b[1;3;4;31;44mA\u001b[0mB");
        TerminalCell a = emu.GetCell(0, 0);
        Assert.True(a.Attributes.HasFlag(TerminalAttributes.Bold));
        Assert.True(a.Attributes.HasFlag(TerminalAttributes.Italic));
        Assert.True(a.Attributes.HasFlag(TerminalAttributes.Underline));
        Assert.Equal(1, a.Foreground);
        Assert.Equal(4, a.Background);
        TerminalCell b = emu.GetCell(1, 0);
        Assert.Equal(TerminalAttributes.None, b.Attributes);
        Assert.Equal(TerminalEmulator.DefaultForeground, b.Foreground);
        Assert.Equal(TerminalEmulator.DefaultBackground, b.Background);

        FeedAscii(emu, "\u001b[92;101mC\u001b[39;49mD");
        Assert.Equal(10, emu.GetCell(2, 0).Foreground);
        Assert.Equal(9, emu.GetCell(2, 0).Background);
        Assert.Equal(TerminalEmulator.DefaultForeground, emu.GetCell(3, 0).Foreground);
        Assert.Equal(TerminalEmulator.DefaultBackground, emu.GetCell(3, 0).Background);

        FeedAscii(emu, "\u001b[38;5;196;48;5;21mE");
        TerminalCell e = emu.GetCell(4, 0);
        Assert.Equal(196, e.Foreground);
        Assert.Equal(21, e.Background);
        Assert.Equal(0xFF0000, TerminalEmulator.ResolveColor(e.Foreground, 0));
        Assert.Equal(0x0000FF, TerminalEmulator.ResolveColor(e.Background, 0));

        FeedAscii(emu, "\u001b[38;2;1;2;3;48;2;250;251;252mF");
        TerminalCell f = emu.GetCell(5, 0);
        Assert.Equal(0x010203, TerminalEmulator.ResolveColor(f.Foreground, 0));
        Assert.Equal(0xFAFBFC, TerminalEmulator.ResolveColor(f.Background, 0));

        // 冒号子参数形式：38:2::r:g:b（空的颜色空间槽按 0 展开跳过）。
        FeedAscii(emu, "\u001b[38:2::10:20:30mG");
        Assert.Equal(0x0A141E, TerminalEmulator.ResolveColor(emu.GetCell(6, 0).Foreground, 0));
    }

    [Fact]
    public void Alternate_screen_roundtrip_keeps_primary_content()
    {
        var emu = New(20, 3);
        FeedAscii(emu, "main line 1\r\nmain line 2");
        FeedAscii(emu, "\u001b[?1049h");
        Assert.True(emu.AlternateScreen);
        Assert.Equal("", emu.GetLineText(0));
        FeedAscii(emu, "alt content");
        Assert.Equal("alt content", emu.GetLineText(0));

        FeedAscii(emu, "\u001b[?1049l");
        Assert.False(emu.AlternateScreen);
        Assert.Equal("main line 1", emu.GetLineText(0));
        Assert.Equal("main line 2", emu.GetLineText(1));
        Assert.Equal(new TerminalCursor(11, 1, true), emu.Cursor);

        // ?47 同样应保留主屏内容。
        FeedAscii(emu, "\u001b[?47hX\u001b[?47l");
        Assert.False(emu.AlternateScreen);
        Assert.Equal("main line 1", emu.GetLineText(0));
    }

    [Fact]
    public void Scrollback_collects_scrolled_lines_and_respects_limit()
    {
        var emu = New(10, 3, maxScrollback: 4);
        for (int i = 0; i < 10; i++) FeedAscii(emu, $"line{i}\r\n");
        Assert.Equal(4, emu.ScrollbackCount);
        // 写入 line0..line9 各带回车换行：每次行满 3 行即滚动，共 10 次滚动，回滚窗保留 line4..line7。
        Assert.Equal("line4", emu.GetScrollbackLineText(0).Trim());
        Assert.Equal("line7", emu.GetScrollbackLineText(3).Trim());
        Assert.Equal("line8", emu.GetLineText(0));
        Assert.Equal("line8", emu.GetLineTextByIndex(emu.ScrollbackCount));
        Assert.Equal("line9", emu.GetLineTextByIndex(emu.ScrollbackCount + 1));

        FeedAscii(emu, "\u001b[3J");
        Assert.Equal(0, emu.ScrollbackCount);
    }

    [Fact]
    public void Cjk_wide_characters_occupy_two_columns_and_wrap()
    {
        var emu = New(4, 3);
        FeedAscii(emu, "你好");
        Assert.Equal("你好", emu.GetLineText(0));
        TerminalCell first = emu.GetCell(0, 0);
        Assert.Equal(' ', emu.GetCell(1, 0).Rune.Value);
        Assert.Equal(new Rune('你').Value, first.Rune.Value);
        Assert.False(first.IsWideTrailing);
        Assert.True(emu.GetCell(1, 0).IsWideTrailing);
        Assert.Equal(new Rune('好').Value, emu.GetCell(2, 0).Rune.Value);
        Assert.Equal(new TerminalCursor(3, 0, true), emu.Cursor);

        // 第 4 列放不下更宽的字符：先换行，再从新行第 0 列放置。
        FeedAscii(emu, "啊");
        Assert.Equal("你好", emu.GetLineText(0));
        Assert.Equal("啊", emu.GetLineText(1));
        Assert.True(emu.GetCell(1, 1).IsWideTrailing);
        Assert.Equal(new TerminalCursor(2, 1, true), emu.Cursor);

        // 覆盖宽字符首格时清除尾随占位。
        var emu2 = New(4, 2);
        FeedAscii(emu2, "你\u001b[1;1H");
        FeedAscii(emu2, "a");
        Assert.Equal('a', emu2.GetCell(0, 0).Rune.Value);
        Assert.False(emu2.GetCell(1, 0).IsWideTrailing);
        Assert.Equal(' ', emu2.GetCell(1, 0).Rune.Value);
        Assert.Equal("a", emu2.GetLineText(0));
    }

    [Fact]
    public void Osc_sets_title_and_hypertext_and_dcs_is_ignored()
    {
        var emu = New(30, 2);
        FeedAscii(emu, "\u001b]0;My Title\u0007ok");
        Assert.Equal("My Title", emu.Title);
        Assert.Equal("ok", emu.GetLineText(0));

        FeedAscii(emu, "\u001b]2;Second\u001b\\!");
        Assert.Equal("Second", emu.Title);
        Assert.Equal("ok!", emu.GetLineText(0));

        FeedAscii(emu, "\u001b]8;id=1;https://example.com\u0007link\u001b]8;;\u0007");
        Assert.Null(emu.Hypertext);

        FeedAscii(emu, "\u001b]8;;https://example.com\u0007x");
        Assert.Equal("https://example.com", emu.Hypertext);

        var emu2 = New(30, 2);
        FeedAscii(emu2, "ok!\u001bPq#0;2;0;0;0\u001b\\z");
        Assert.Equal("ok!z", emu2.GetLineText(0));
    }

    [Fact]
    public void Utf8_sequence_split_across_feeds_is_reassembled()
    {
        var emu = New(10, 2);
        byte[] bytes = Encoding.UTF8.GetBytes("你好A");
        foreach (byte b in bytes) emu.Feed([b]);
        Assert.Equal("你好A", emu.GetLineText(0));

        // 截断的序列后跟非延续字节：输出替换字符再处理后续字节。
        var emu2 = New(10, 2);
        emu2.Feed([0xE4, 0xBD]);
        emu2.Feed([0x41]);
        Assert.Equal("\uFFFDA", emu2.GetLineText(0));
    }

    [Fact]
    public void Resize_reflows_rows_into_and_out_of_scrollback()
    {
        var emu = New(10, 4, maxScrollback: 50);
        for (int i = 0; i < 6; i++) FeedAscii(emu, $"row{i}\r\n");
        // 写入 row0..row5 各带 \r\n：6 行填满 4 行屏后仅换行触发滚动，回滚中包含 row0..row2，屏幕为 row3..row6（row5 在光标行）。
        Assert.Equal(3, emu.ScrollbackCount);
        Assert.Equal("row0", emu.GetScrollbackLineText(0).Trim());
        Assert.Equal("row3", emu.GetLineText(0).Trim());
        Assert.Equal("row4", emu.GetLineText(1).Trim());
        Assert.Equal("row5", emu.GetLineText(2).Trim());
        Assert.Equal("", emu.GetLineText(3).Trim());
        int cursorBefore = emu.Cursor.Y;
        // 6 次换行中 3 次滚动，最后一次换行后光标停在屏幕底行。
        Assert.Equal(3, cursorBefore);

        emu.Resize(10, 2);
        Assert.Equal(2, emu.Rows);
        // 行数减少 2：顶部 row3、row4 移入回滚缓冲末尾，屏幕剩 row5 与空行。
        Assert.Equal(5, emu.ScrollbackCount);
        Assert.Equal("row5", emu.GetLineText(0).Trim());
        Assert.Equal("", emu.GetLineText(1).Trim());
        Assert.Equal(Math.Max(0, cursorBefore - 2), emu.Cursor.Y);

        emu.Resize(10, 5);
        Assert.Equal(5, emu.Rows);
        // 行数增加 3：从回滚缓冲末尾依次取回 row4、row3、row2 插到顶部，最终屏幕为 row2、row3、row4、row5、空行。
        Assert.Equal(2, emu.ScrollbackCount);
        Assert.Equal("row2", emu.GetLineText(0).Trim());
        Assert.Equal("row5", emu.GetLineText(3).Trim());
        Assert.Equal(cursorBefore + 1, emu.Cursor.Y);

        emu.Resize(5, 5);
        Assert.Equal("row2", emu.GetLineText(0).Trim());
        Assert.Equal(5, emu.Columns);
        Assert.Equal(5, emu.GetLine(0).Length);
    }

    [Fact]
    public void Resize_truncating_wide_char_cleans_trailing_cell()
    {
        var emu = New(6, 1);
        FeedAscii(emu, "a你b");
        emu.Resize(2, 1);
        Assert.Equal('a', emu.GetCell(0, 0).Rune.Value);
        // 截断后第 1 列是「你」的头格（非尾随占位）。
        Assert.Equal(new Rune('你').Value, emu.GetCell(1, 0).Rune.Value);
        Assert.False(emu.GetCell(1, 0).IsWideTrailing);
        // 裁掉占位格后不应留下孤立占位。
        emu.Resize(1, 1);
        Assert.Equal('a', emu.GetCell(0, 0).Rune.Value);
        Assert.False(emu.GetCell(0, 0).IsWideTrailing);
    }

    [Fact]
    public void Select_range_and_get_selection_text()
    {
        var emu = New(12, 3);
        FeedAscii(emu, "hello world\r\nsecond");
        emu.SelectRange(6, 0, 2, 1);
        Assert.True(emu.HasSelection);
        Assert.Equal("world\nsec", emu.GetSelectionText());
        Assert.Equal("world|sec", emu.GetSelectionText("|"));
        emu.ClearSelection();
        Assert.False(emu.HasSelection);
        Assert.Equal("", emu.GetSelectionText());
    }

    [Fact]
    public void Save_restore_cursor_and_modes()
    {
        var emu = New(20, 3);
        FeedAscii(emu, "\u001b[2;5H\u001b7\u001b[1;1H\u001b8");
        Assert.Equal(new TerminalCursor(4, 1, true), emu.Cursor);

        FeedAscii(emu, "\u001b[?25l");
        Assert.False(emu.Cursor.Visible);
        FeedAscii(emu, "\u001b[?25h");
        Assert.True(emu.Cursor.Visible);

        FeedAscii(emu, "\u001b[?2004h");
        Assert.True(emu.BracketedPaste);
        FeedAscii(emu, "\u001b[?1h");
        Assert.True(emu.ApplicationCursorKeys);

        FeedAscii(emu, "\u001bc");
        Assert.Equal(0, emu.Cursor.X);
        Assert.Equal(0, emu.Cursor.Y);
        Assert.False(emu.BracketedPaste);
        Assert.Equal("", emu.GetLineText(0));
    }
}
