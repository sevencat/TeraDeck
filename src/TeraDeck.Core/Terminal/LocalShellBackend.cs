using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using TeraDeck.Core.Logging;

namespace TeraDeck.Core.Terminal;

/// <summary>本地 shell 候选类型（发现顺序固定：pwsh → powershell → cmd → bash → WSL）。</summary>
public enum LocalShellKind
{
    Pwsh,
    WindowsPowerShell,
    Cmd,
    Bash,
    Wsl,
}

/// <summary>发现的本地 shell 可执行文件。</summary>
public sealed record LocalShellCandidate(LocalShellKind Kind, string Executable, string DisplayName, string? Distro = null)
{
    /// <summary>用于启动的 Shell 名（WSL 用 <c>wsl:&lt;distro&gt;</c> 伪名）。</summary>
    public string ShellId => Kind == LocalShellKind.Wsl ? $"wsl:{Distro}" : Executable;
}

/// <summary>本地 shell 发现：只做文件存在性检查，不启动外部进程。可注入存在性判断便于测试。</summary>
public static class LocalShellDiscovery
{
    /// <summary>各类 shell 的可执行文件名候选（按优先级）。</summary>
    public static IReadOnlyList<string> ExecutableNames(LocalShellKind kind) => kind switch
    {
        LocalShellKind.Pwsh => ["pwsh.exe"],
        LocalShellKind.WindowsPowerShell => ["powershell.exe"],
        LocalShellKind.Cmd => ["cmd.exe"],
        LocalShellKind.Bash => ["bash.exe"],
        LocalShellKind.Wsl => ["wsl.exe"],
        _ => Array.Empty<string>(),
    };

    /// <summary>按固定顺序查找可用 shell；每个类型取首个存在的可执行文件。</summary>
    public static IReadOnlyList<LocalShellCandidate> Discover(Func<string, bool>? exists = null, string? pathVariable = null, string? systemDirectory = null, string? programFiles = null)
    {
        exists ??= DefaultExists;
        pathVariable ??= Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        systemDirectory ??= Environment.GetFolderPath(Environment.SpecialFolder.System);
        programFiles ??= Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        var dirs = new List<string>();
        dirs.AddRange(pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        if (!string.IsNullOrEmpty(systemDirectory))
        {
            dirs.Add(systemDirectory);
            string? windows = Path.GetDirectoryName(systemDirectory);
            if (!string.IsNullOrEmpty(windows)) dirs.Add(Path.Combine(windows, "System32", "WindowsPowerShell", "v1.0"));
        }
        if (!string.IsNullOrEmpty(programFiles))
        {
            dirs.Add(Path.Combine(programFiles, "PowerShell", "7"));
            dirs.Add(Path.Combine(programFiles, "Git", "bin"));
        }

        var result = new List<LocalShellCandidate>();
        LocalShellKind[] order = [LocalShellKind.Pwsh, LocalShellKind.WindowsPowerShell, LocalShellKind.Cmd, LocalShellKind.Bash, LocalShellKind.Wsl];
        foreach (LocalShellKind kind in order)
        {
            string? found = null;
            foreach (string name in ExecutableNames(kind))
            {
                foreach (string dir in dirs)
                {
                    string full = Path.Combine(dir.Trim(), name);
                    if (exists(full)) { found = full; break; }
                }
                if (found is not null) break;
            }
            if (found is not null)
                result.Add(new LocalShellCandidate(kind, found, kind.ToString()));
        }
        return result;
    }

    private static bool DefaultExists(string path)
    {
        try { return File.Exists(path); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

/// <summary>
/// 本地终端后端（§5.1）：Windows 用 ConPTY（CreatePseudoConsole + STARTUPINFOEX + 读写线程），
/// 非 Windows 暂不支持（Unix PTY 后续补）。输出经 <see cref="Output"/> 推送原始字节，退出经 <see cref="Exited"/>。
/// </summary>
public sealed class LocalShellBackend : ITerminalBackend
{
    private readonly ILog _log;
    private IntPtr _pseudoConsole;
    private SafeFileHandle? _inputWrite;
    private SafeFileHandle? _outputRead;
    private SafeFileHandle? _inputRead;
    private SafeFileHandle? _outputWrite;
    private SafeProcessHandle? _process;
    private Thread? _readThread;
    private Thread? _waitThread;
    private CancellationTokenSource? _cts;
    private bool _started;
    private bool _disposed;
    private int _exitRaised;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private TerminalSize _size = new(80, 24);

    public LocalShellBackend(ILog? log = null)
    {
        _log = log ?? NullLog.Instance;
    }

    public TerminalBackendInfo Info { get; } = new("local.shell");

    public event Action<ReadOnlyMemory<byte>>? Output;

    public event Action<TerminalExit>? Exited;

    public TerminalSize Size => _size;

    public string ShellExecutable { get; private set; } = string.Empty;

    public int ProcessId { get; private set; }

    public Task StartAsync(TerminalStartOptions options, CancellationToken cancellationToken)
    {
        if (_started) throw new InvalidOperationException("后端已启动。");
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("本地 ConPTY 后端目前仅支持 Windows。");

        TerminalSize size = options.Size ?? new TerminalSize(80, 24);
        _size = size;
        (string executable, string[] args) = ResolveCommand(options);
        ShellExecutable = executable;

        IntPtr hInRead = IntPtr.Zero, hInWrite = IntPtr.Zero, hOutRead = IntPtr.Zero, hOutWrite = IntPtr.Zero;
        try
        {
            if (!Native.CreatePipe(out hInRead, out hInWrite, IntPtr.Zero, 0))
                throw new IOException($"CreatePipe(input) 失败: {Marshal.GetLastWin32Error()}");
            if (!Native.CreatePipe(out hOutRead, out hOutWrite, IntPtr.Zero, 0))
                throw new IOException($"CreatePipe(output) 失败: {Marshal.GetLastWin32Error()}");

            int hr = Native.CreatePseudoConsole(new Native.Coord((short)size.Columns, (short)size.Rows), hInRead, hOutWrite, 0, out _pseudoConsole);
            if (hr != 0) throw new IOException($"CreatePseudoConsole 失败: 0x{hr:X8}");

            IntPtr attrList = IntPtr.Zero;
            IntPtr cmdLinePtr = IntPtr.Zero;
            try
            {
                IntPtr sizePtr = IntPtr.Zero;
                Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref sizePtr);
                attrList = Marshal.AllocHGlobal(sizePtr);
                if (!Native.InitializeProcThreadAttributeList(attrList, 1, 0, ref sizePtr))
                    throw new IOException($"InitializeProcThreadAttributeList 失败: {Marshal.GetLastWin32Error()}");
                if (!Native.UpdateProcThreadAttribute(attrList, 0, Native.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, _pseudoConsole, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new IOException($"UpdateProcThreadAttribute 失败: {Marshal.GetLastWin32Error()}");

                var startupInfo = new Native.STARTUPINFOEX();
                startupInfo.StartupInfo.cb = Marshal.SizeOf<Native.STARTUPINFOEX>();
                startupInfo.lpAttributeList = attrList;

                cmdLinePtr = Marshal.StringToHGlobalUni(Native.BuildCommandLine(executable, args));
                string? cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrEmpty(cwd)) cwd = null;
                // 宿主进程若带控制台（如测试宿主），子进程会继承宿主的标准输入句柄并被 ConPTY 路由到宿主控制台，
                // 导致写入输入管道的数据无效。启动期间临时将宿主 STD_INPUT_HANDLE 置为无效句柄，子进程启动后立即还原。
                bool ok;
                Native.PROCESS_INFORMATION pi;
                IntPtr savedStdIn = Native.GetStdHandle(Native.STD_INPUT_HANDLE);
                bool stdInReplaced = Native.SetStdHandle(Native.STD_INPUT_HANDLE, new IntPtr(-1));
                // 输出/错误句柄同样置空：宿主若带控制台，子进程会把输出写到宿主控制台而非 ConPTY。
                IntPtr savedStdOut = Native.GetStdHandle(Native.STD_OUTPUT_HANDLE);
                IntPtr savedStdErr = Native.GetStdHandle(Native.STD_ERROR_HANDLE);
                bool stdOutReplaced = Native.SetStdHandle(Native.STD_OUTPUT_HANDLE, new IntPtr(-1));
                bool stdErrReplaced = Native.SetStdHandle(Native.STD_ERROR_HANDLE, new IntPtr(-1));
                try
                {
                    ok = Native.CreateProcessW(
                        executable, cmdLinePtr, IntPtr.Zero, IntPtr.Zero, false,
                        Native.EXTENDED_STARTUPINFO_PRESENT | Native.CREATE_UNICODE_ENVIRONMENT,
                        IntPtr.Zero, cwd, ref startupInfo, out pi);
                }
                finally
                {
                    if (stdInReplaced) Native.SetStdHandle(Native.STD_INPUT_HANDLE, savedStdIn);
                    if (stdOutReplaced) Native.SetStdHandle(Native.STD_OUTPUT_HANDLE, savedStdOut);
                    if (stdErrReplaced) Native.SetStdHandle(Native.STD_ERROR_HANDLE, savedStdErr);
                }
                if (!ok) throw new IOException($"CreateProcessW 失败: {Marshal.GetLastWin32Error()}");
                _process = new SafeProcessHandle(pi.hProcess, ownsHandle: true);
                ProcessId = pi.dwProcessId;
                if (pi.hThread != IntPtr.Zero) Native.CloseHandle(pi.hThread);
            }
            finally
            {
                if (cmdLinePtr != IntPtr.Zero) Marshal.FreeHGlobal(cmdLinePtr);
                if (attrList != IntPtr.Zero)
                {
                    Native.DeleteProcThreadAttributeList(attrList);
                    Marshal.FreeHGlobal(attrList);
                }
            }

            // ConPTY 不接管管道句柄所有权：由本类持有并在 Dispose 时关闭。
            _inputRead = new SafeFileHandle(hInRead, ownsHandle: true);
            _outputWrite = new SafeFileHandle(hOutWrite, ownsHandle: true);
            hInRead = IntPtr.Zero;
            hOutWrite = IntPtr.Zero;
            _inputWrite = new SafeFileHandle(hInWrite, ownsHandle: true);
            _outputRead = new SafeFileHandle(hOutRead, ownsHandle: true);
            hInWrite = IntPtr.Zero;
            hOutRead = IntPtr.Zero;

            _cts = new CancellationTokenSource();
            _started = true;
            _readThread = new Thread(ReadLoop) { IsBackground = true, Name = "TeraDeck-PTY-Read" };
            _readThread.Start();
            _waitThread = new Thread(WaitLoop) { IsBackground = true, Name = "TeraDeck-PTY-Wait" };
            _waitThread.Start();
            return Task.CompletedTask;
        }
        catch
        {
            CloseHandlesAndConsole();
            if (hInRead != IntPtr.Zero) Native.CloseHandle(hInRead);
            if (hInWrite != IntPtr.Zero) Native.CloseHandle(hInWrite);
            if (hOutRead != IntPtr.Zero) Native.CloseHandle(hOutRead);
            if (hOutWrite != IntPtr.Zero) Native.CloseHandle(hOutWrite);
            throw;
        }
    }

    private static (string Executable, string[] Args) ResolveCommand(TerminalStartOptions options)
    {
        string[] extra = options.Arguments?.ToArray() ?? Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(options.Shell))
        {
            IReadOnlyList<LocalShellCandidate> discovered = LocalShellDiscovery.Discover();
            if (discovered.Count == 0)
                throw new InvalidOperationException("未找到可用的本地 shell（pwsh/powershell/cmd/bash/wsl）。");
            LocalShellCandidate first = discovered[0];
            if (first.Kind == LocalShellKind.Wsl)
                return (first.Executable, [.. extra is { Length: > 0 } ? extra : new[] { "--cd", "~" }]);
            return (first.Executable, extra);
        }

        string shell = options.Shell;
        if (shell.StartsWith("wsl:", StringComparison.OrdinalIgnoreCase))
        {
            string distro = shell["wsl:".Length..];
            string wsl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");
            if (!File.Exists(wsl)) wsl = "wsl.exe";
            List<string> args = [];
            if (!string.IsNullOrEmpty(distro)) { args.Add("-d"); args.Add(distro); }
            args.AddRange(extra);
            return (wsl, args.ToArray());
        }

        return (shell, extra);
    }

    private void ReadLoop()
    {
        byte[] buffer = new byte[8192];
        SafeFileHandle handle = _outputRead!;
        try
        {
            while (true)
            {
                // 进程退出后仍需继续读到管道 EOF（ReadFile 失败/返回 0），否则尾部输出会丢失。
                bool ok = Native.ReadFile(handle, buffer, (uint)buffer.Length, out uint read, IntPtr.Zero);
                if (!ok || read == 0) break;
                Output?.Invoke(new ReadOnlyMemory<byte>(buffer, 0, (int)read).ToArray());
            }
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log.Warn($"终端读取线程异常: {ex.Message}");
        }
        // 读线程自己退出后唤醒等待线程：EOF 通常发生在进程退出（或 ConPTY 关闭）之后。
        _readDone.TrySetResult();
    }

    private readonly TaskCompletionSource _readDone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void WaitLoop()
    {
        SafeProcessHandle? process = _process;
        if (process is null) return;
        try
        {
            uint wait = Native.WaitForSingleObject(process, Native.INFINITE);
            int exitCode = -1;
            if (wait == 0 && Native.GetExitCodeProcess(process, out uint code)) exitCode = unchecked((int)code);
            // 进程退出后给读线程短暂时间把缓冲输出读完（ConPTY 通常在退出时关闭输出端），随后再发退出事件。
            // 若 ConPTY 仍持有输出端未关闭，ReadFile 会一直阻塞；此时应主动关闭伪控制台让读取以 EOF 结束。
            if (!_readDone.Task.Wait(300))
            {
                IntPtr pc = Interlocked.Exchange(ref _pseudoConsole, IntPtr.Zero);
                if (pc != IntPtr.Zero)
                {
                    try { Native.ClosePseudoConsole(pc); } catch { }
                }
                _readDone.Task.Wait(1000);
            }
            if (Interlocked.Exchange(ref _exitRaised, 1) == 0)
                Exited?.Invoke(new TerminalExit(exitCode));
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            _log.Warn($"终端等待线程异常: {ex.Message}");
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (data.IsEmpty) return;
        SafeFileHandle? handle = _inputWrite;
        if (handle is null || handle.IsInvalid) return;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] bytes = data.ToArray();
            if (!Native.WriteFile(handle, bytes, (uint)bytes.Length, out uint _, IntPtr.Zero))
            {
                int err = Marshal.GetLastWin32Error();
                if (err != Native.ERROR_BROKEN_PIPE && err != Native.ERROR_INVALID_HANDLE)
                    _log.Warn($"写入终端失败: {err}");
            }
        }
        catch (ObjectDisposedException) { }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task ResizeAsync(TerminalSize size, CancellationToken cancellationToken)
    {
        if (size.Columns < 1 || size.Rows < 1) return Task.CompletedTask;
        _size = size;
        IntPtr pc = _pseudoConsole;
        if (pc != IntPtr.Zero)
        {
            int hr = Native.ResizePseudoConsole(pc, new Native.Coord((short)size.Columns, (short)size.Rows));
            if (hr != 0) _log.Warn($"ResizePseudoConsole 失败: 0x{hr:X8}");
        }
        return Task.CompletedTask;
    }

    public Task DisconnectAsync()
    {
        DisposeCore();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        DisposeCore();
        return ValueTask.CompletedTask;
    }

    private void DisposeCore()
    {
        if (_disposed) return;
        _disposed = true;
        _cts?.Cancel();
        CloseHandlesAndConsole();
        try { if (_process is { IsInvalid: false } p) Native.WaitForSingleObject(p, 500); } catch { }
        _process?.Dispose();
        _process = null;
        _readThread?.Join(500);
        _waitThread?.Join(500);
    }

    private void CloseHandlesAndConsole()
    {
        try { _inputWrite?.Dispose(); } catch { }
        try { _outputRead?.Dispose(); } catch { }
        try { _inputRead?.Dispose(); } catch { }
        try { _outputWrite?.Dispose(); } catch { }
        _inputWrite = null;
        _outputRead = null;
        _inputRead = null;
        _outputWrite = null;
        IntPtr pc = Interlocked.Exchange(ref _pseudoConsole, IntPtr.Zero);
        if (pc != IntPtr.Zero)
        {
            try { Native.ClosePseudoConsole(pc); } catch { }
        }
    }

    private static class Native
    {
        public const int ERROR_BROKEN_PIPE = 109;
        public const int ERROR_INVALID_HANDLE = 6;
        public const uint INFINITE = 0xFFFFFFFF;
        public const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        public static readonly IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = (IntPtr)0x00020016;

        [StructLayout(LayoutKind.Sequential)]
        public struct Coord
        {
            public short X;
            public short Y;
            public Coord(short x, short y) { X = x; Y = y; }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct STARTUPINFO
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, IntPtr lpPipeAttributes, int nSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern int CreatePseudoConsole(Coord size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern int ResizePseudoConsole(IntPtr hPC, Coord size);

        [DllImport("kernel32.dll")]
        public static extern void ClosePseudoConsole(IntPtr hPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

        [DllImport("kernel32.dll")]
        public static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CreateProcessW(
            string? lpApplicationName, IntPtr lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
            bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
            ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        public const int STD_INPUT_HANDLE = -10;
        public const int STD_OUTPUT_HANDLE = -11;
        public const int STD_ERROR_HANDLE = -12;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetStdHandle(int nStdHandle, IntPtr hHandle);

        public static string BuildCommandLine(string executable, string[] args)
        {
            var sb = new StringBuilder();
            AppendQuoted(sb, executable);
            foreach (string arg in args)
            {
                sb.Append(' ');
                AppendQuoted(sb, arg);
            }
            return sb.ToString();
        }

        private static void AppendQuoted(StringBuilder sb, string value)
        {
            if (value.Length == 0) { sb.Append("\"\""); return; }
            bool needsQuote = value.Any(char.IsWhiteSpace) || value.Contains('"');
            if (!needsQuote) { sb.Append(value); return; }
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                    sb.Append(c);
                }
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
        }
    }
}

/// <summary>本地终端模块：注册 <c>local.shell</c> 后端工厂。</summary>
public sealed class LocalTerminalModule : Modules.ITeraDeckModule
{
    public string Id => "terminal.local";

    public IReadOnlyList<string> DependsOn => Array.Empty<string>();

    public void Configure(Modules.IServiceRegistry services)
    {
        services.AddTerminalBackend(new LocalShellBackendFactory());
    }
}

/// <summary>本地终端后端工厂（Kind=<c>local.shell</c>，与 <c>ConnectionProfile.Kind</c> 对齐）。</summary>
public sealed class LocalShellBackendFactory : ITerminalBackendFactory
{
    public string Kind => "local.shell";

    public ITerminalBackend Create() => new LocalShellBackend();
}
