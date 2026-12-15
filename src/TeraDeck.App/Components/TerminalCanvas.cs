using System.Text;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Platform;
using AwAUI.Text;
using AwAUI.UI;
using TeraDeck.App.Stores;
using TeraDeck.Core.Terminal;

namespace TeraDeck.App.Components;

/// <summary>
/// M1 本地终端画布：基于 <see cref="DrawingSurface"/> 自绘模拟器网格，并接管键盘、滚轮与文本输入。
/// 组件不声明公共可写属性，因此无需源生成器胶水代码；状态全部来自 <see cref="TerminalStore"/>。
/// </summary>
public sealed partial class TerminalCanvas : Component
{
    const float FontSize = 15f;

    // 终端配色（暗色）。模拟器的默认前景/背景分别用 0xD4D4D4 / 0x1E1E1E 解析。
    const int DefaultFgRgb = 0xD4D4D4;
    const int DefaultBgRgb = 0x1E1E1E;
    static readonly Color s_defaultFg = Color.FromRgb(0xD4, 0xD4, 0xD4);
    static readonly Color s_defaultBg = Color.FromRgb(0x1E, 0x1E, 0x1E);
    static readonly Color s_cursorColor = new(0xAE / 255f, 0xAF / 255f, 0xB8 / 255f, 0.55f);

    static readonly string[] s_monoFamilies = ["Cascadia Mono", "Consolas", "Courier New", "monospace"];

    TerminalStore? _storeCache;
    readonly Ref<Element> _surfaceRef = new();
    readonly TerminalInputClient _inputClient;
    readonly Dictionary<int, FontFace?> _fallbackCache = new();

    TerminalStore Store => _storeCache ??= UseStore<TerminalStore>();

    // 最近一次测量/绘制得到的单元格尺寸（逻辑像素，已乘 DPI 缩放）。
    float _cellW = 9f;
    float _cellH = 18f;
    float _baseline = 14f;
    float _scale = 1f;
    FontFace? _mono;
    bool _monoResolved;

    public TerminalCanvas()
    {
        _inputClient = new TerminalInputClient(this);
    }

    protected override Node Build()
    {
        TerminalStore store = Store;
        return new Div
        {
            Class = "td-terminal",
            Style = "flex:1;min-height:0;display:flex;",
            Children =
            {
                new DrawingSurface
                {
                    Class = "td-terminal__surface",
                    Style = "width:100%;height:100%;",
                    TabIndex = 0,
                    Measure = OnMeasure,
                    Draw = OnDraw,
                    PaintVersion = store.PaintVersion,
                    AlwaysRepaint = false,
                    ClipToBounds = true,
                    OnContentBoxChanged = OnContentBoxChanged,
                    Ref = _surfaceRef,
                    TextInputClient = _inputClient,
                    OnClick = _ => FocusCanvas(),
                    OnKeyDown = OnKeyDown,
                    OnWheel = OnWheel,
                    OnFocus = _ =>
                    {
                        Store.IsFocused = true;
                        Store.MarkViewDirty();
                    },
                    OnBlur = _ =>
                    {
                        Store.IsFocused = false;
                        Store.MarkViewDirty();
                    },
                },
            },
        };
    }

    protected override void OnMount()
    {
        // 每次进入终端视图都会创建新的画布组件：挂载时启动会话（Store 会先结束可能残留的旧会话）。
        Store.AttachView();
        FocusCanvas();
    }

    protected override void OnUnmount()
    {
        Store.DetachView();
    }

    void FocusCanvas()
    {
        _surfaceRef.Current?.Focus(new FocusOptions { Origin = FocusOrigin.Programmatic, PreventScroll = true });
    }

    // ---------------------------------------------------------------- 布局

    Size OnMeasure(DrawingSurfaceMeasureContext ctx)
    {
        float w = ctx.AvailableWidth;
        float h = ctx.AvailableHeight;
        if (!float.IsFinite(w) || w <= 0) w = 800f;
        if (!float.IsFinite(h) || h <= 0) h = 480f;
        return new Size(w, h);
    }

    void OnContentBoxChanged(Rect box, float scale)
    {
        _scale = scale > 0 ? scale : 1f;
        TextEngine? engine = ResolveTextEngine();
        if (engine is null) return;
        MeasureCell(engine);
        int cols = Math.Max(2, (int)MathF.Floor(box.Width / _cellW));
        int rows = Math.Max(1, (int)MathF.Floor(box.Height / _cellH));
        Store.RequestGridSize(cols, rows);
    }

    TextEngine? ResolveTextEngine() =>
        _surfaceRef.Current is DrawingSurfaceElement surface ? surface.TextEngine : null;

    void MeasureCell(TextEngine engine)
    {
        FontFace? mono = ResolveMono(engine);
        if (mono is null)
        {
            _cellW = 9f * _scale;
            _cellH = 18f * _scale;
            _baseline = 14f * _scale;
            return;
        }
        float px = FontSize * _scale;
        float advanceUnits = mono.TryGetGlyph('M', out ushort glyph) ? mono.GetAdvance(glyph) : mono.Metrics.UnitsPerEm / 2f;
        float cellW = MathF.Max(1f, advanceUnits * mono.Metrics.GetScale(px));
        float lineH = mono.Metrics.LineHeight * mono.Metrics.GetScale(px);
        if (lineH < px * 1.15f) lineH = px * 1.15f;
        _cellW = cellW;
        _cellH = lineH;
        _baseline = mono.Metrics.Ascender * mono.Metrics.GetScale(px);
    }

    FontFace? ResolveMono(TextEngine engine)
    {
        if (_monoResolved) return _mono;
        _monoResolved = true;
        FontFace? face = engine.Fonts.Match(new FontQuery(s_monoFamilies));
        if (face is null) face = engine.Fonts.Match(new FontQuery("monospace"));
        if (face is null) face = engine.Fonts.Match(new FontQuery("sans-serif"));
        _mono = face;
        return face;
    }

    // ---------------------------------------------------------------- 绘制

    void OnDraw(DrawingSurfacePaintContext ctx)
    {
        TextEngine engine = ctx.TextEngine;
        float scale = ctx.Scale > 0 ? ctx.Scale : 1f;
        _scale = scale;
        FontFace? mono = ResolveMono(engine);
        if (mono is not null) MeasureCell(engine);

        DrawingContext dc = ctx.DrawingContext;
        Rect box = ctx.ContentBox;
        // 背景铺满内容盒。
        dc.FillRect(box, s_defaultBg);

        if (mono is null) return;

        TerminalStore store = Store;
        TerminalEmulator emulator = store.Emulator;
        int cols = emulator.Columns;
        int rows = emulator.Rows;
        if (cols <= 0 || rows <= 0) return;

        int scrollback = emulator.ScrollbackCount;
        int offset = Math.Clamp(store.ScrollOffset, 0, Math.Max(0, scrollback));
        int totalLines = scrollback + rows;
        // 视口顶部对应的总行索引（0..ScrollbackCount-1 为回滚行，其后为可见屏行）。
        int firstVisible = scrollback + rows - rows - offset;
        int visibleRows = Math.Min(rows, (int)MathF.Ceiling(box.Height / _cellH) + 1);

        float px = FontSize * scale;
        FontQuery baseQuery = new(s_monoFamilies);

        ushort[] glyphs = new ushort[1];
        Point[] positions = new Point[1];

        for (int vy = 0; vy < visibleRows; vy++)
        {
            int totalIndex = firstVisible + vy;
            if (totalIndex < 0 || totalIndex >= totalLines) break;
            ReadOnlySpan<TerminalCell> line = totalIndex < scrollback
                ? emulator.GetLineByIndex(totalIndex)
                : emulator.GetLine(totalIndex - scrollback);

            float yTop = box.Y + vy * _cellH;
            float baselineY = yTop + _baseline;

            for (int x = 0; x < cols && x < line.Length; x++)
            {
                TerminalCell cell = line[x];
                if (cell.IsWideTrailing) continue;
                float xLeft = box.X + x * _cellW;
                Rect cellRect = new(xLeft, yTop, _cellW, _cellH);

                TerminalAttributes attrs = cell.Attributes;
                bool inverse = (attrs & TerminalAttributes.Inverse) != 0;
                bool invisible = (attrs & TerminalAttributes.Invisible) != 0;
                Color fg = FromRgbInt(TerminalEmulator.ResolveColor(cell.Foreground, DefaultFgRgb));
                Color bg = FromRgbInt(TerminalEmulator.ResolveColor(cell.Background, DefaultBgRgb));
                if (inverse) (fg, bg) = (bg, fg);
                if ((attrs & TerminalAttributes.Dim) != 0) fg = Color.Lerp(fg, s_defaultBg, 0.45f);

                if (inverse || bg != s_defaultBg)
                {
                    dc.FillRect(cellRect, bg);
                }

                float widthPx = _cellW;
                bool wide = IsWide(cell.Rune);
                if (wide) widthPx = _cellW * 2f;

                if (!cell.IsEmpty && !invisible)
                {
                    FontFace face = ResolveFace(engine, mono, baseQuery, cell.Rune, out ushort glyph);
                    {
                        GlyphRunFlags flags = GlyphRunFlags.None;
                        if ((attrs & TerminalAttributes.Bold) != 0) flags |= GlyphRunFlags.SyntheticBold;
                        if ((attrs & TerminalAttributes.Italic) != 0) flags |= GlyphRunFlags.SyntheticOblique;

                        glyphs[0] = glyph;
                        positions[0] = new Point(xLeft, baselineY);
                        GlyphRun run = new(face, px, glyphs, positions, flags);
                        dc.DrawGlyphRun(run, new Point(0, 0), new Paint(fg));
                    }
                    if ((attrs & TerminalAttributes.Underline) != 0)
                    {
                        float uy = baselineY + MathF.Max(1.5f, px * 0.12f);
                        dc.FillRect(new Rect(xLeft, uy, widthPx, MathF.Max(1f, scale)), fg);
                    }
                    if ((attrs & TerminalAttributes.Strike) != 0)
                    {
                        float sy = baselineY - px * 0.3f;
                        dc.FillRect(new Rect(xLeft, sy, widthPx, MathF.Max(1f, scale)), fg);
                    }
                }
            }
        }

        // 光标：聚焦、可见且处于底部视口时绘制块状光标。
        TerminalCursor cursor = emulator.Cursor;
        if (cursor.Visible && store.IsFocused && offset == 0 && cursor.X >= 0 && cursor.X < cols && cursor.Y >= 0 && cursor.Y < rows)
        {
            float cx = box.X + cursor.X * _cellW;
            float cy = box.Y + cursor.Y * _cellH;
            dc.FillRect(new Rect(cx, cy, _cellW, _cellH), s_cursorColor);
            TerminalCell c = emulator.GetCell(cursor.X, cursor.Y);
            if (!c.IsEmpty && !c.IsWideTrailing)
            {
                FontFace face = ResolveFace(engine, mono, baseQuery, c.Rune, out ushort glyph);
                if (glyph != 0)
                {
                    glyphs[0] = glyph;
                    positions[0] = new Point(cx, cy + _baseline);
                    GlyphRun run = new(face, px, glyphs, positions);
                    dc.DrawGlyphRun(run, new Point(0, 0), new Paint(s_defaultBg));
                }
            }
        }
    }

    FontFace ResolveFace(TextEngine engine, FontFace mono, in FontQuery baseQuery, Rune rune, out ushort glyph)
    {
        if (mono.TryGetGlyph(rune.Value, out glyph)) return mono;
        int cp = rune.Value;
        if (!_fallbackCache.TryGetValue(cp, out FontFace? fb))
        {
            fb = engine.Fonts.Fallback(cp, in baseQuery, null);
            _fallbackCache[cp] = fb;
        }
        if (fb is not null && fb != mono && fb.TryGetGlyph(cp, out ushort g))
        {
            glyph = g;
            return fb;
        }
        if (mono.TryGetGlyph(0xFFFD, out ushort notdef))
        {
            glyph = notdef;
            return mono;
        }
        glyph = 0;
        return mono;
    }

    static bool IsWide(Rune rune)
    {
        int cp = rune.Value;
        return (cp >= 0x1100 && cp <= 0x115F) || (cp >= 0x2E80 && cp <= 0xA4CF) || (cp >= 0xAC00 && cp <= 0xD7A3)
            || (cp >= 0xF900 && cp <= 0xFAFF) || (cp >= 0xFE30 && cp <= 0xFE4F) || (cp >= 0xFF00 && cp <= 0xFF60)
            || (cp >= 0xFFE0 && cp <= 0xFFE6) || (cp >= 0x1F300 && cp <= 0x1FAFF) || (cp >= 0x20000 && cp <= 0x3FFFD);
    }

    static Color FromRgbInt(int rgb) => Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));

    // ---------------------------------------------------------------- 输入

    void OnWheel(WheelEvent e)
    {
        // ScrollManager 先派发可取消的 wheel；PreventDefault 后不再把滚动交给祖先容器。
        e.PreventDefault();
        float cellH = _cellH > 0 ? _cellH : 18f;
        float linesF = e.DeltaY;
        if (e.DeltaMode == WheelDeltaMode.Page) linesF *= Math.Max(1, Store.Rows);
        else if (e.DeltaMode == WheelDeltaMode.Pixel) linesF /= cellH;
        int lines = (int)MathF.Round(linesF);
        if (lines == 0 && linesF != 0) lines = linesF > 0 ? 1 : -1;
        // AwAUI WheelEvent.DeltaY：正值 = 向下滚动（DOM wheel 约定）。
        // ScrollOffset 表示距底部的行数：向下看更新的内容 → 减小直至 0；向上看历史 → 增大。
        Store.ScrollByLines(-lines);
    }

    void OnKeyDown(KeyEvent e)
    {
        bool ctrl = (e.Modifiers & KeyModifiers.Control) != 0;
        bool alt = (e.Modifiers & KeyModifiers.Alt) != 0;
        bool shift = (e.Modifiers & KeyModifiers.Shift) != 0;
        bool meta = (e.Modifiers & KeyModifiers.Meta) != 0;

        PhysicalKey pk = e.PhysicalKey;
        TerminalKey key = pk switch
        {
            PhysicalKey.Enter or PhysicalKey.NumpadEnter => TerminalKey.Enter,
            PhysicalKey.Tab => TerminalKey.Tab,
            PhysicalKey.Backspace => TerminalKey.Backspace,
            PhysicalKey.Escape => TerminalKey.Escape,
            PhysicalKey.Delete => TerminalKey.Delete,
            PhysicalKey.Insert => TerminalKey.Insert,
            PhysicalKey.Home => TerminalKey.Home,
            PhysicalKey.End => TerminalKey.End,
            PhysicalKey.PageUp => TerminalKey.PageUp,
            PhysicalKey.PageDown => TerminalKey.PageDown,
            PhysicalKey.ArrowUp => TerminalKey.ArrowUp,
            PhysicalKey.ArrowDown => TerminalKey.ArrowDown,
            PhysicalKey.ArrowLeft => TerminalKey.ArrowLeft,
            PhysicalKey.ArrowRight => TerminalKey.ArrowRight,
            PhysicalKey.F1 => TerminalKey.F1,
            PhysicalKey.F2 => TerminalKey.F2,
            PhysicalKey.F3 => TerminalKey.F3,
            PhysicalKey.F4 => TerminalKey.F4,
            PhysicalKey.F5 => TerminalKey.F5,
            PhysicalKey.F6 => TerminalKey.F6,
            PhysicalKey.F7 => TerminalKey.F7,
            PhysicalKey.F8 => TerminalKey.F8,
            PhysicalKey.F9 => TerminalKey.F9,
            PhysicalKey.F10 => TerminalKey.F10,
            PhysicalKey.F11 => TerminalKey.F11,
            PhysicalKey.F12 => TerminalKey.F12,
            _ => TerminalKey.Unknown,
        };

        // Ctrl+V 粘贴（仅在剪贴板可用时）。
        if (ctrl && !alt && !meta && pk == PhysicalKey.KeyV)
        {
            e.PreventDefault();
            e.StopPropagation();
            _ = PasteAsync();
            return;
        }

        if (key != TerminalKey.Unknown)
        {
            e.PreventDefault();
            e.StopPropagation();
            byte[] bytes = MapAndEncode(key, null, ctrl, alt, shift);
            _ = Store.WriteAsync(bytes);
            return;
        }

        // 可打印字符由 ITextInputClient.Commit 负责，避免与平台文本派发重复输入。
        // 这里只处理带 Ctrl/Alt 的组合键（如 Ctrl+C 发出 0x03）。
        bool isPrintable = e.Key.Length == 1 && !char.IsControl(e.Key[0]);
        if (isPrintable && (ctrl || alt) && !meta)
        {
            e.PreventDefault();
            e.StopPropagation();
            byte[] bytes = MapAndEncode(TerminalKey.Character, e.Key, ctrl, alt, shift);
            if (bytes.Length > 0) _ = Store.WriteAsync(bytes);
        }
    }

    byte[] MapAndEncode(TerminalKey key, string? text, bool ctrl, bool alt, bool shift)
    {
        TerminalKeyModifiers tmods = TerminalKeyModifiers.None;
        if (ctrl) tmods |= TerminalKeyModifiers.Control;
        if (alt) tmods |= TerminalKeyModifiers.Alt;
        if (shift) tmods |= TerminalKeyModifiers.Shift;
        return TerminalKeyMapper.Map(key, text, tmods, Store.Emulator.ApplicationCursorKeys, ctrl, alt, shift);
    }

    async Task PasteAsync()
    {
        Clipboard? clip = Root?.Input.Clipboard;
        if (clip is null) return;
        string? text;
        try { text = await clip.GetTextAsync(); }
        catch { return; }
        if (string.IsNullOrEmpty(text)) return;
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        byte[] wrapped = TerminalKeyMapper.WrapPaste(utf8, Store.Emulator.BracketedPaste);
        await Store.WriteAsync(wrapped);
    }

    internal void CommitText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        _ = Store.WriteAsync(Encoding.UTF8.GetBytes(text));
    }

    // ---------------------------------------------------------------- IME / 文本客户端

    sealed class TerminalInputClient : ITextInputClient
    {
        readonly TerminalCanvas _owner;
        TextInputRange _selection;

        public TerminalInputClient(TerminalCanvas owner) => _owner = owner;

        public TextInputOptions Options => new(TextInputContentType.Text, multiline: false, autoCorrect: false);

        public int Length => 0;

        public TextInputRange Selection { get => _selection; set => _selection = value; }

        public TextInputRange? Composition => null;

        public string GetText(TextInputRange range) => string.Empty;

        public Rect GetCaretRect()
        {
            if (_owner._surfaceRef.Current is { } e)
            {
                Rect r = e.GetBoundingClientRect();
                return new Rect(r.X, r.Y, 2, _owner._cellH);
            }
            return default;
        }

        public Rect GetTextBounds(TextInputRange range) => GetCaretRect();

        public void SetComposition(string text, TextInputRange selection) { }

        public void Commit(string text) => _owner.CommitText(text);

        public void ReplaceRange(TextInputRange range, string text) => _owner.CommitText(text);
    }
}
