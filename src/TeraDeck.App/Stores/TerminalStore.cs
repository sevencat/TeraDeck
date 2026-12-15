using System.Text;
using AwAUI.Threading;
using AwAUI.UI;
using TeraDeck.App.Services;
using TeraDeck.Core.Terminal;

namespace TeraDeck.App.Stores;

/// <summary>
/// M1 本地终端会话状态：持有一个 <see cref="ITerminalBackend"/>、模拟器与输出泵。
/// 后端线程只入队原始字节；UI 线程在 <see cref="Drain"/> 中喂给模拟器，再经 <see cref="PaintVersion"/> 通知画布重绘。
/// </summary>
public sealed partial class TerminalStore : ReactiveStore
{
    public const string LocalKind = "local.shell";

    private IDispatcher? _dispatcher;
    private ITerminalBackend? _backend;
    private TerminalEmulator _emulator = new(80, 24);
    private TerminalOutputPump _pump = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private int _pendingNotify;
    private bool _wired;
    private volatile bool _running;
    private volatile bool _viewAttached;

    [State(0)] public partial int PaintVersion { get; set; }

    [State(false)] public partial bool IsFocused { get; set; }

    [State(false)] public partial bool IsRunning { get; set; }

    [State("就绪")] public partial string Status { get; set; }

    [State(80)] public partial int Columns { get; set; }

    [State(24)] public partial int Rows { get; set; }

    [State(0)] public partial int ScrollOffset { get; set; }

    public TerminalEmulator Emulator => _emulator;

    /// <summary>当前可见文本（诊断与测试用）。</summary>
    public string ScreenText => _emulator.GetVisibleText();

    public int ScrollbackCount => _emulator.ScrollbackCount;

    /// <summary>画布挂载/卸载时调用（UI 线程）。卸载即离开终端视图，停止会话；再次挂载时重新启动。</summary>
    public void AttachView()
    {
        _viewAttached = true;
        _ = StartSessionAsync();
    }

    public void DetachView()
    {
        _viewAttached = false;
        _ = DisposeAsync();
    }

    /// <summary>由画布在首帧获得内容盒尺寸后请求列/行数，随后调用 <see cref="ResizeAsync"/>。</summary>
    public void RequestGridSize(int columns, int rows)
    {
        if (columns == Columns && rows == Rows) return;
        Columns = columns;
        Rows = rows;
        if (_running && _viewAttached) _ = ResizeAsyncSafeAsync(columns, rows);
    }

    private async Task ResizeAsyncSafeAsync(int columns, int rows)
    {
        try { await ResizeAsync(columns, rows).ConfigureAwait(true); }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { Status = $"调整尺寸失败：{ex.Message}"; }
    }

    /// <summary>启动本地 shell 会话（幂等）。</summary>
    public async Task StartSessionAsync(CancellationToken cancellationToken = default)
    {
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            // 在 UI 线程调用：记住调度器供后端线程封送回 UI 线程使用。
            _dispatcher ??= Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
            if (_running) return;
            ITerminalBackendFactory factory = AppServices.Core.TerminalBackends.FirstOrDefault(f => f.Kind == LocalKind)
                ?? throw new InvalidOperationException("未注册 local.shell 终端后端工厂。");
            ITerminalBackend backend = factory.Create();
            TerminalEmulator emulator = new(Columns, Rows);
            TerminalOutputPump pump = new();
            _emulator = emulator;
            _pump = pump;
            _backend = backend;
            _outputBackend = backend;
            backend.Output += OnBackendOutput;
            backend.Exited += OnBackendExited;
            _wired = true;
            try
            {
                await backend.StartAsync(new TerminalStartOptions(Size: new TerminalSize(Columns, Rows)), cancellationToken).ConfigureAwait(true);
                _running = true;
                IsRunning = true;
                Status = "运行中";
            }
            catch (Exception ex)
            {
                Status = $"启动失败：{ex.Message}";
                IsRunning = false;
                _wired = false;
                UnwireOutput();
                backend.Output -= OnBackendOutput;
                backend.Exited -= OnBackendExited;
                _backend = null;
                try { await backend.DisposeAsync().ConfigureAwait(true); } catch { }
                PaintVersion++;
            }
        }
        finally
        {
            _startGate.Release();
        }
    }

    private void OnBackendExited(TerminalExit exit)
    {
        _running = false;
        MarkDirty();
    }

    /// <summary>在 UI 线程调用：立即标脏画布（焦点、滚动等与后端输出无关的重绘）。</summary>
    public void MarkViewDirty()
    {
        if (IsDisposed) return;
        IDispatcher? dispatcher = _dispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Post(MarkViewDirty);
            return;
        }
        PaintVersion++;
    }

    /// <summary>后端线程触发：合并为一次 UI 线程唤醒。</summary>
    private void MarkDirty()
    {
        if (Interlocked.Exchange(ref _pendingNotify, 1) == 1) return;
        if (IsDisposed) { Interlocked.Exchange(ref _pendingNotify, 0); return; }
        // 后端线程只入队原始字节，这里负责把 Drain 投递到 UI 线程。
        // 注意：AwAUI 生成的状态属性 setter 在非 UI 线程写入时会经 NeedsMarshal 延迟封送到调度器，
        // 因此在后端线程直接 Drain 会导致状态不同步、绘制读到半更新状态；必须始终在 UI 线程执行 Drain。
        IDispatcher? dispatcher = _dispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;
        if (dispatcher is null)
        {
            Interlocked.Exchange(ref _pendingNotify, 0);
            return;
        }
        _ = Task.Run(() => dispatcher.Post(() =>
        {
            Interlocked.Exchange(ref _pendingNotify, 0);
            if (!IsDisposed) Drain();
        }));
    }

    /// <summary>在 UI 线程调用：把输出泵中已到达的数据喂给模拟器并刷新视图。</summary>
    public int Drain()
    {
        int chunks = _pump.Drain(_emulator);
        TerminalEmulator emulator = _emulator;
        if (!_running && _wired)
        {
            bool wasRunning = IsRunning;
            if (wasRunning) IsRunning = false;
            if (_backend is { } b)
            {
                Status = "已退出";
                _wired = false;
                UnwireOutput();
                b.Exited -= OnBackendExited;
                _backend = null;
                _ = b.DisposeAsync().AsTask();
            }
        }
        Columns = emulator.Columns;
        Rows = emulator.Rows;
        // 仅当用户停在底部（跟随模式）时新输出才自动滚动；停留在历史位置时不打扰。
        if (chunks > 0 && ScrollOffset != 0)
        {
            int max = emulator.ScrollbackCount;
            ScrollOffset = Math.Clamp(ScrollOffset, 0, max);
        }
        if (chunks > 0 || !_running) PaintVersion++;
        return chunks;
    }

    private void OnBackendOutput(ReadOnlyMemory<byte> data)
    {
        _pump.Enqueue(data);
        MarkDirty();
    }

    private void UnwireOutput()
    {
        if (_outputBackend is not null)
        {
            _outputBackend.Output -= OnBackendOutput;
            _outputBackend = null;
        }
    }

    private ITerminalBackend? _outputBackend;

    public async Task WriteAsync(byte[] data, CancellationToken cancellationToken = default)
    {
        if (data.Length == 0) return;
        ITerminalBackend? backend = _backend;
        if (backend is null) return;
        if (ScrollOffset != 0) ScrollOffset = 0;
        try
        {
            await backend.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
    }

    public Task ResizeAsync(int columns, int rows)
    {
        columns = Math.Max(2, columns);
        rows = Math.Max(1, rows);
        TerminalEmulator emulator = _emulator;
        if (emulator.Columns != columns || emulator.Rows != rows) emulator.Resize(columns, rows);
        Columns = columns;
        Rows = rows;
        PaintVersion++;
        ITerminalBackend? backend = _backend;
        if (backend is null) return Task.CompletedTask;
        try
        {
            return backend.ResizeAsync(new TerminalSize(columns, rows), CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            return Task.CompletedTask;
        }
    }

    public void ScrollByLines(int deltaLines)
    {
        if (deltaLines == 0) return;
        int max = _emulator.ScrollbackCount;
        int next = Math.Clamp(ScrollOffset + deltaLines, 0, max);
        if (next == ScrollOffset) return;
        ScrollOffset = next;
        PaintVersion++;
    }

    public void ScrollTo(int offset)
    {
        int max = _emulator.ScrollbackCount;
        int next = Math.Clamp(offset, 0, max);
        if (next == ScrollOffset) return;
        ScrollOffset = next;
        PaintVersion++;
    }

    /// <summary>停止并释放当前会话（离开终端视图时调用）；Store 本身仍可再次启动会话。</summary>
    public async Task DisposeAsync()
    {
        _running = false;
        Interlocked.Exchange(ref _pendingNotify, 0);
        ITerminalBackend? backend = _backend;
        _backend = null;
        if (backend is not null && _wired)
        {
            _wired = false;
            UnwireOutput();
            backend.Exited -= OnBackendExited;
        }
        _wired = false;
        IsRunning = false;
        Status = "已退出";
        if (backend is null) return;
        try { await backend.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    protected override void OnDispose()
    {
        Interlocked.Exchange(ref _pendingNotify, 1);
        ITerminalBackend? backend = _backend;
        _backend = null;
        _running = false;
        if (backend is not null)
        {
            if (_wired)
            {
                _wired = false;
                UnwireOutput();
                backend.Exited -= OnBackendExited;
            }
            try { backend.DisposeAsync().AsTask().Wait(1000); } catch { }
        }
        _startGate.Dispose();
    }

    /// <summary>把模拟器可见文本整理成便于诊断的单行摘要。</summary>
    public string DescribeScreen()
    {
        string text = _emulator.GetVisibleText();
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == '\r') continue;
            sb.Append(c == '\n' ? '⏎' : c);
        }
        return sb.ToString();
    }
}
