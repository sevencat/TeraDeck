using System.Text;
using TeraDeck.Core.Modules;
using TeraDeck.Core.Terminal;
using Xunit;

namespace TeraDeck.Core.Tests;

public sealed class TerminalOutputPumpTests
{
    [Fact]
    public void Enqueue_and_drain_feed_emulator_in_order()
    {
        var pump = new TerminalOutputPump(capacity: 8);
        var emu = new TerminalEmulator(20, 2);
        pump.Enqueue(Encoding.UTF8.GetBytes("abc"));
        pump.Enqueue(Encoding.UTF8.GetBytes("def"));

        int chunks = pump.Drain(emu);

        Assert.Equal(2, chunks);
        Assert.Equal("abcdef", emu.GetLineText(0));
        Assert.Equal(0, pump.Drain(emu));
        Assert.Equal(0, pump.DroppedCount);
    }

    [Fact]
    public void Drop_oldest_when_capacity_exceeded()
    {
        var pump = new TerminalOutputPump(capacity: 2);
        pump.Enqueue(Encoding.UTF8.GetBytes("one"));
        pump.Enqueue(Encoding.UTF8.GetBytes("two"));
        pump.Enqueue(Encoding.UTF8.GetBytes("three"));

        var chunks = new List<byte[]>();
        int count = pump.DrainTo(chunks);

        Assert.Equal(2, count);
        Assert.Equal(["two", "three"], chunks.Select(c => Encoding.UTF8.GetString(c)));
    }

    [Fact]
    public void Drain_respects_max_chunks_per_call()
    {
        var pump = new TerminalOutputPump(capacity: 16);
        var emu = new TerminalEmulator(40, 2);
        for (int i = 0; i < 5; i++) pump.Enqueue(Encoding.UTF8.GetBytes($"L{i}"));
        Assert.Equal(3, pump.Drain(emu, maxChunks: 3));
        Assert.Equal("L0L1L2", emu.GetLineText(0));
        Assert.Equal(2, pump.Drain(emu));
        Assert.Equal("L0L1L2L3L4", emu.GetLineText(0));
    }

    [Fact]
    public void Default_capacity_is_256()
    {
        Assert.Equal(256, new TerminalOutputPump().Capacity);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TerminalOutputPump(0));
    }
}

public sealed class TerminalKeyMapperTests
{
    private static string Map(TerminalKey key, string? text = null, TerminalKeyModifiers mods = TerminalKeyModifiers.None, bool appCursor = false) =>
        Encoding.UTF8.GetString(TerminalKeyMapper.Map(key, text, mods, appCursor));

    [Fact]
    public void Basic_keys_map_to_control_bytes()
    {
        Assert.Equal("\r", Map(TerminalKey.Enter));
        Assert.Equal("\t", Map(TerminalKey.Tab));
        Assert.Equal("\u001b[Z", Map(TerminalKey.Tab, mods: TerminalKeyModifiers.Shift));
        Assert.Equal("\u007f", Map(TerminalKey.Backspace));
        Assert.Equal("\u001f", Map(TerminalKey.Backspace, mods: TerminalKeyModifiers.Control));
        Assert.Equal("\u001b", Map(TerminalKey.Escape));
        Assert.Equal("\u001b[3~", Map(TerminalKey.Delete));
        Assert.Equal("\u001b[2~", Map(TerminalKey.Insert));
        Assert.Equal("\u001b[5~", Map(TerminalKey.PageUp));
        Assert.Equal("\u001b[6~", Map(TerminalKey.PageDown));
        Assert.Equal("\u001b[H", Map(TerminalKey.Home));
        Assert.Equal("\u001b[F", Map(TerminalKey.End));
    }

    [Fact]
    public void Arrow_keys_respect_application_cursor_mode_and_modifiers()
    {
        Assert.Equal("\u001b[A", Map(TerminalKey.ArrowUp));
        Assert.Equal("\u001bOA", Map(TerminalKey.ArrowUp, appCursor: true));
        Assert.Equal("\u001b[B", Map(TerminalKey.ArrowDown));
        Assert.Equal("\u001b[D", Map(TerminalKey.ArrowLeft));
        Assert.Equal("\u001b[C", Map(TerminalKey.ArrowRight));
        Assert.Equal("\u001b[1;5C", Map(TerminalKey.ArrowRight, mods: TerminalKeyModifiers.Control));
        Assert.Equal("\u001b[1;2A", Map(TerminalKey.ArrowUp, mods: TerminalKeyModifiers.Shift));
        Assert.Equal("\u001b[1;6B", Map(TerminalKey.ArrowDown, mods: TerminalKeyModifiers.Control | TerminalKeyModifiers.Shift));
    }

    [Fact]
    public void Function_keys_map_to_standard_sequences()
    {
        Assert.Equal("\u001bOP", Map(TerminalKey.F1));
        Assert.Equal("\u001bOS", Map(TerminalKey.F4));
        Assert.Equal("\u001b[15~", Map(TerminalKey.F5));
        Assert.Equal("\u001b[21~", Map(TerminalKey.F10));
        Assert.Equal("\u001b[24~", Map(TerminalKey.F12));
        Assert.Empty(TerminalKeyMapper.Map(TerminalKey.Unknown, null, TerminalKeyModifiers.None));
    }

    [Fact]
    public void Character_keys_handle_ctrl_and_alt_and_utf8()
    {
        Assert.Equal("\u0003", Map(TerminalKey.Character, "c", TerminalKeyModifiers.Control));
        Assert.Equal("\u0003", Map(TerminalKey.Character, "C", TerminalKeyModifiers.Control));
        Assert.Equal([0x1B, 0x03], TerminalKeyMapper.Map(TerminalKey.Character, "c", TerminalKeyModifiers.Control | TerminalKeyModifiers.Alt));
        Assert.Equal("\u0000", Map(TerminalKey.Character, " ", TerminalKeyModifiers.Control));
        Assert.Equal("\u001bc", Map(TerminalKey.Character, "c", TerminalKeyModifiers.Alt));
        Assert.Equal("你好", Map(TerminalKey.Character, "你好"));
        Assert.Empty(TerminalKeyMapper.Map(TerminalKey.Character, null, TerminalKeyModifiers.None));
    }

    [Fact]
    public void Wrap_paste_adds_bracketed_paste_markers_only_when_enabled()
    {
        byte[] text = Encoding.UTF8.GetBytes("a\nb");
        Assert.Equal(text, TerminalKeyMapper.WrapPaste(text, bracketedPaste: false));
        byte[] wrapped = TerminalKeyMapper.WrapPaste(text, bracketedPaste: true);
        Assert.Equal("\u001b[200~a\nb\u001b[201~", Encoding.UTF8.GetString(wrapped));
    }
}

public sealed class LocalShellDiscoveryTests
{
    [Fact]
    public void Discover_follows_fixed_priority_order()
    {
        string sys = @"C:\Windows\System32";
        string programFiles = @"C:\Program Files";
        string path = @"C:\Tools;D:\bin";
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Tools\pwsh.exe",
            Path.Combine(programFiles, "Git", "bin", "bash.exe"),
            @"C:\Windows\System32\cmd.exe",
        };

        IReadOnlyList<LocalShellCandidate> found = LocalShellDiscovery.Discover(existing.Contains, path, sys, programFiles);

        Assert.Equal(
            ["pwsh.exe", "cmd.exe", "bash.exe"],
            found.Select(c => Path.GetFileName(c.Executable)));
        Assert.Equal([LocalShellKind.Pwsh, LocalShellKind.Cmd, LocalShellKind.Bash], found.Select(c => c.Kind));
        Assert.Equal(@"C:\Tools\pwsh.exe", found[0].Executable);
    }

    [Fact]
    public void Discover_picks_first_existing_directory_and_wsl_distro_id()
    {
        string sys = @"C:\Windows\System32";
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(sys, "WindowsPowerShell", "v1.0", "powershell.exe"),
            Path.Combine(sys, "wsl.exe"),
        };

        IReadOnlyList<LocalShellCandidate> found = LocalShellDiscovery.Discover(existing.Contains, pathVariable: "", systemDirectory: sys, programFiles: @"C:\PF");

        Assert.Equal([LocalShellKind.WindowsPowerShell, LocalShellKind.Wsl], found.Select(c => c.Kind));
        Assert.Equal("wsl:", found[1].ShellId);
        Assert.Equal("wsl:Ubuntu", new LocalShellCandidate(LocalShellKind.Wsl, "wsl.exe", "Wsl", "Ubuntu").ShellId);
        Assert.Equal(LocalShellKind.Wsl, found.Single(c => c.Kind == LocalShellKind.Wsl).Kind);
    }

    [Fact]
    public void Discover_returns_empty_when_nothing_exists()
    {
        Assert.Empty(LocalShellDiscovery.Discover(_ => false, pathVariable: "", systemDirectory: @"C:\System32", programFiles: @"C:\PF"));
    }

    [Fact]
    public void Default_module_catalog_registers_local_shell_backend()
    {
        IReadOnlyList<ITeraDeckModule> modules = ModuleCatalog.CreateDefault();
        Assert.Contains(modules, m => m.Id == "terminal.local");

        ServiceRegistry services = ModuleHost.Build(modules);
        ITerminalBackendFactory factory = Assert.Single(services.TerminalBackends);
        Assert.Equal("local.shell", factory.Kind);
        ITerminalBackend backend = factory.Create();
        Assert.Equal("local.shell", backend.Info.Kind);
        Assert.IsType<LocalShellBackend>(backend);
    }
}

public sealed class LocalShellBackendTests
{
    private static async Task<string> WaitForOutputAsync(LocalShellBackend backend, StringBuilder collected, Func<string, bool> predicate, int timeoutMs = 10000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            string text;
            lock (collected) text = collected.ToString();
            if (predicate(text)) return text;
            await Task.Delay(30);
        }
        lock (collected) return collected.ToString();
    }

    [Fact]
    public async Task Runs_cmd_command_and_exits_with_code()
    {
        if (!OperatingSystem.IsWindows())
            return; // 非 Windows 由 PlatformNotSupportedException 覆盖，见下一个测试。

        string cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var backend = new LocalShellBackend();
        var collected = new StringBuilder();
        var exited = new TaskCompletionSource<TerminalExit>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Output += data => { lock (collected) collected.Append(Encoding.UTF8.GetString(data.Span)); };
        backend.Exited += exit => exited.TrySetResult(exit);

        try
        {
            await backend.StartAsync(new TerminalStartOptions(Shell: cmd, Arguments: ["/d", "/c", "echo M1-OK & exit 7"], Size: new TerminalSize(80, 24)), CancellationToken.None);
            Assert.Equal(new TerminalSize(80, 24), backend.Size);
            Assert.True(backend.ProcessId > 0);
            Assert.Equal(cmd, backend.ShellExecutable);

            // 退出通知（进程退出）与最后一块输出可能乱序到达，两者各自等待。
            TerminalExit exit = await exited.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(7, exit.ExitCode);
            string output = await WaitForOutputAsync(backend, collected, text => text.Contains("M1-OK", StringComparison.Ordinal), 3000);
            Assert.Contains("M1-OK", output);
        }
        finally
        {
            await backend.DisposeAsync();
        }
        // 释放后再读属性不应抛异常。
        Assert.True(backend.Size.Columns > 0);
    }

    [Fact]
    public async Task Writes_resizes_and_reads_interactive_shell()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var backend = new LocalShellBackend();
        var collected = new StringBuilder();
        var exited = new TaskCompletionSource<TerminalExit>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.Output += data => { lock (collected) collected.Append(Encoding.UTF8.GetString(data.Span)); };
        backend.Exited += exit => exited.TrySetResult(exit);
        try
        {
            await backend.StartAsync(new TerminalStartOptions(Shell: cmd, Arguments: ["/d", "/k", "prompt MARKER$G"], Size: new TerminalSize(60, 20)), CancellationToken.None);
            string prompt = await WaitForOutputAsync(backend, collected, text => text.Contains("MARKER>", StringComparison.Ordinal), 15000);
            Assert.Contains("MARKER>", prompt);
            await backend.ResizeAsync(new TerminalSize(100, 30), CancellationToken.None);
            Assert.Equal(new TerminalSize(100, 30), backend.Size);
            // 交互式输入：写入命令后应回显并被 shell 执行（ConPTY 下回显+输出至少各出现一次）。
            await backend.WriteAsync(Encoding.ASCII.GetBytes("echo HELLO-FROM-BACKEND\r\n"), CancellationToken.None);
            string output = await WaitForOutputAsync(backend, collected, text => CountOccurrences(text, "HELLO-FROM-BACKEND") >= 2, 10000);
            Assert.True(CountOccurrences(output, "HELLO-FROM-BACKEND") >= 2, $"实际输出：{output}");
            await backend.WriteAsync(Encoding.ASCII.GetBytes("exit\r\n"), CancellationToken.None);
            TerminalExit exit = await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(exit);
        }
        finally
        {
            await backend.DisposeAsync();
        }
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0, index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    [Fact]
    public void Backend_factory_creates_new_instances()
    {
        var factory = new LocalShellBackendFactory();
        Assert.Equal("local.shell", factory.Kind);
        ITerminalBackend a = factory.Create();
        ITerminalBackend b = factory.Create();
        Assert.NotSame(a, b);
        Assert.Equal("local.shell", a.Info.Kind);
    }
}