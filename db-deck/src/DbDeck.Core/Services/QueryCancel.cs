using System.Diagnostics;

namespace DbDeck.Core.Services;

/// <summary>
/// 运行中查询注册表（对应 dbx <c>crates/dbx-core/src/query/query_cancel.rs</c> 的 <c>RunningQueries</c>）：
/// 按 executionId 登记执行中的查询及其取消令牌，支持按 id 取消、等待终态、按连接/会话作用域取消与诊断。
/// </summary>
public sealed class QueryCancelRegistry
{
    /// <summary>已脱离（调用方放弃等待）的登记在显式取消前仍可到达的保留期（dbx <c>DETACHED_REGISTRATION_GRACE_PERIOD</c> = 30 分钟）。</summary>
    public static readonly TimeSpan DetachedRegistrationGracePeriod = TimeSpan.FromMinutes(30);

    /// <summary>默认取消耗时上限（dbx 前端 <c>CANCEL_QUERY_TIMEOUT_MS</c> = 10s）。</summary>
    public static readonly TimeSpan DefaultCancelWaitTimeout = TimeSpan.FromSeconds(10);

    private sealed class RunningTask
    {
        public long RegistrationId { get; init; }
        public CancellationTokenSource Cts { get; init; } = new();
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool RememberCompletion { get; init; }
        public bool ExplicitKind { get; init; }
        public string Kind { get; init; } = QueryTaskKind.Query;
        public string? ConnectionId { get; init; }
        public string? Database { get; init; }
        public string? ClientSessionId { get; init; }
        public string? OwnerScope { get; init; }
        public string? PoolKey { get; set; }
        public Action? Interrupt { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, RunningTask> _inner = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime CompletedAt, bool DatabaseTerminal)> _completed = new(StringComparer.Ordinal);
    private long _nextRegistrationId;

    /// <summary>登记一次执行，返回登记句柄；释放句柄时自动清理登记。</summary>
    public QueryRegistration Register(string executionId) => RegisterTask(executionId, QueryTaskMetadata.Default, rememberCompletion: false);

    /// <summary>按元数据登记一次执行。</summary>
    public QueryRegistration RegisterTask(string executionId, QueryTaskMetadata metadata, bool rememberCompletion = false)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var task = new RunningTask
        {
            RegistrationId = Interlocked.Increment(ref _nextRegistrationId),
            RememberCompletion = rememberCompletion,
            Kind = metadata.ExplicitKind ? metadata.Kind : KindFromClientSessionId(metadata.ClientSessionId),
            ConnectionId = metadata.ConnectionId,
            Database = metadata.Database,
            ClientSessionId = metadata.ClientSessionId,
            OwnerScope = metadata.OwnerScope ?? OwnerScopeFromClientSessionId(metadata.ClientSessionId),
        };
        RunningTask? previous;
        lock (_gate)
        {
            PruneCompletedLocked();
            _completed.Remove(executionId);
            _inner.TryGetValue(executionId, out previous);
            _inner[executionId] = task;
        }
        if (previous is not null)
        {
            try { previous.Cts.Cancel(); } catch { }
            previous.Completion.TrySetResult(true);
            Action? interrupt = previous.Interrupt;
            previous.Interrupt = null;
            interrupt?.Invoke();
        }
        return new QueryRegistration(this, executionId, task.RegistrationId, task.Cts);
    }

    /// <summary>为一次已登记的查询登记驱动中断回调（如 MySQL KILL QUERY）；若已取消则立即执行。</summary>
    public void RegisterInterrupt(string executionId, Action interrupt)
    {
        ArgumentNullException.ThrowIfNull(interrupt);
        lock (_gate)
        {
            if (_inner.TryGetValue(executionId, out RunningTask? task) && !task.Cts.IsCancellationRequested)
            {
                task.Interrupt = interrupt;
                return;
            }
        }
        interrupt();
    }

    /// <summary>取消指定执行：触发取消令牌并调用已登记的中断。未找到返回 false。</summary>
    public bool Cancel(string executionId)
    {
        Action? interrupt;
        lock (_gate)
        {
            if (!_inner.TryGetValue(executionId, out RunningTask? task)) return false;
            try { task.Cts.Cancel(); } catch { }
            interrupt = task.Interrupt;
            task.Interrupt = null;
        }
        interrupt?.Invoke();
        return true;
    }

    /// <summary>测试用：当前登记数与已登记中断回调数（对应 dbx <c>registration_counts</c>）。</summary>
    public (int Tasks, int Interrupts) RegistrationCounts()
    {
        lock (_gate) return (_inner.Count, _inner.Values.Count(t => t.Interrupt is not null));
    }

    /// <summary>测试用：登记任务的类型（对应 dbx <c>task_kind</c>）。</summary>
    public string? TaskKind(string executionId)
    {
        lock (_gate) return _inner.TryGetValue(executionId, out RunningTask? task) ? task.Kind : null;
    }

    /// <summary>不取消，只等待终态（对应 dbx <c>wait_for_completion</c>）。</summary>
    public async Task<CancellationWaitResult> WaitForCompletionAsync(string executionId, TimeSpan timeout)
    {
        Task<bool>? completion;
        lock (_gate)
        {
            completion = _inner.TryGetValue(executionId, out RunningTask? task) ? task.Completion.Task : null;
        }
        if (completion is not null && timeout > TimeSpan.Zero)
            await Task.WhenAny(completion, Task.Delay(timeout)).ConfigureAwait(false);
        return CompletedExecutionResult(executionId);
    }

    /// <summary>取消并等待执行到达终态（对应 dbx <c>cancel_and_wait</c>）。</summary>
    public async Task<CancellationWaitResult> CancelAndWaitAsync(string executionId, TimeSpan timeout)
    {
        Task<bool>? completion;
        lock (_gate)
        {
            completion = _inner.TryGetValue(executionId, out RunningTask? task) ? task.Completion.Task : null;
        }
        if (completion is null) return CompletedExecutionResult(executionId);
        if (!Cancel(executionId)) return CompletedExecutionResult(executionId);
        bool terminal = false;
        if (timeout <= TimeSpan.Zero)
        {
            terminal = completion.IsCompleted;
        }
        else
        {
            var sw = Stopwatch.StartNew();
            while (!completion.IsCompleted && sw.Elapsed < timeout)
            {
                Task finished = await Task.WhenAny(completion, Task.Delay(timeout - sw.Elapsed)).ConfigureAwait(false);
                if (finished == completion) { terminal = true; break; }
            }
            terminal = completion.IsCompleted;
        }
        return new CancellationWaitResult(true, terminal);
    }

    public int CancelConnection(string connectionId) =>
        CancelMatching(t => string.Equals(t.ConnectionId, connectionId, StringComparison.Ordinal));

    public int CancelClientSession(string clientSessionId) =>
        CancelMatching(t => string.Equals(t.ClientSessionId, clientSessionId, StringComparison.Ordinal));

    public int CancelOwnerScope(string ownerScope) =>
        CancelMatching(t => string.Equals(t.OwnerScope, ownerScope, StringComparison.Ordinal));

    public int CancelAll() => CancelMatching(_ => true);

    public RunningQueryDiagnostics Diagnostics()
    {
        lock (_gate)
        {
            var ids = _inner.Keys.ToList();
            ids.Sort(StringComparer.Ordinal);
            var byConnection = new Dictionary<string, int>(StringComparer.Ordinal);
            int interrupts = 0;
            foreach (RunningTask task in _inner.Values)
            {
                if (task.ConnectionId is not null)
                    byConnection[task.ConnectionId] = byConnection.GetValueOrDefault(task.ConnectionId) + 1;
                if (task.Interrupt is not null) interrupts++;
            }
            return new RunningQueryDiagnostics(ids, byConnection, interrupts);
        }
    }

    /// <summary>关联连接池键（用于诊断某连接池是否有活动任务）。</summary>
    public void SetPoolKey(string executionId, string poolKey)
    {
        lock (_gate)
        {
            if (_inner.TryGetValue(executionId, out RunningTask? task)) task.PoolKey = poolKey;
        }
    }

    public bool IsPoolActive(string poolKey)
    {
        lock (_gate) return _inner.Values.Any(t => string.Equals(t.PoolKey, poolKey, StringComparison.Ordinal));
    }

    private CancellationWaitResult CompletedExecutionResult(string executionId)
    {
        lock (_gate)
        {
            if (_inner.ContainsKey(executionId))
                return new CancellationWaitResult(false, false);
            PruneCompletedLocked();
            bool terminal = _completed.ContainsKey(executionId);
            return new CancellationWaitResult(false, terminal);
        }
    }

    private void PruneCompletedLocked()
    {
        DateTime now = DateTime.UtcNow;
        foreach (string key in _completed.Where(kv => now - kv.Value.CompletedAt >= DetachedRegistrationGracePeriod).Select(kv => kv.Key).ToList())
            _completed.Remove(key);
    }

    private int CancelMatching(Func<RunningTask, bool> predicate)
    {
        List<string> ids;
        lock (_gate)
            ids = _inner.Where(kv => predicate(kv.Value)).Select(kv => kv.Key).ToList();
        int count = 0;
        foreach (string id in ids)
        {
            if (Cancel(id)) count++;
        }
        return count;
    }

    internal void Remove(string executionId, long registrationId, bool databaseTerminal)
    {
        RunningTask? removed = null;
        lock (_gate)
        {
            if (!_inner.TryGetValue(executionId, out RunningTask? task) || task.RegistrationId != registrationId) return;
            if (task.RememberCompletion)
                _completed[executionId] = (DateTime.UtcNow, databaseTerminal);
            _inner.Remove(executionId);
            removed = task;
        }
        if (removed is not null)
        {
            try { removed.Cts.Dispose(); } catch { }
            removed.Completion.TrySetResult(true);
        }
    }

    private static string? OwnerScopeFromClientSessionId(string? clientSessionId)
    {
        if (string.IsNullOrWhiteSpace(clientSessionId)) return null;
        string owner = clientSessionId.Split(':')[0].Trim();
        return owner.Length == 0 ? null : owner;
    }

    internal static string KindFromClientSessionId(string? clientSessionId)
    {
        if (clientSessionId is null) return QueryTaskKind.Query;
        string id = clientSessionId.Trim().ToLowerInvariant();
        if (id.EndsWith(":count", StringComparison.Ordinal)) return QueryTaskKind.Count;
        if (id.EndsWith(":explain", StringComparison.Ordinal)) return QueryTaskKind.Explain;
        if (id.EndsWith(":export", StringComparison.Ordinal)) return QueryTaskKind.Export;
        return QueryTaskKind.Query;
    }
}

public static class QueryTaskKind
{
    public const string Query = "query";
    public const string Count = "count";
    public const string Explain = "explain";
    public const string Export = "export";
    public const string Unknown = "unknown";
}

/// <summary>运行任务元数据（dbx <c>RunningTaskMetadata</c>）。</summary>
public sealed record QueryTaskMetadata
{
    public static QueryTaskMetadata Default { get; } = new();

    public string Kind { get; init; } = QueryTaskKind.Query;

    public bool ExplicitKind { get; init; }

    public string? ConnectionId { get; init; }

    public string? Database { get; init; }

    public string? ClientSessionId { get; init; }

    public string? OwnerScope { get; init; }

    /// <summary>按连接/库/客户端会话构造元数据，Kind 与 OwnerScope 由 ClientSessionId 推导（dbx <c>RunningTaskMetadata::query</c>）。</summary>
    public static QueryTaskMetadata Query(string connectionId, string? database = null, string? clientSessionId = null) => new()
    {
        Kind = QueryCancelRegistry.KindFromClientSessionId(clientSessionId),
        ExplicitKind = false,
        ConnectionId = connectionId,
        Database = database,
        ClientSessionId = clientSessionId,
        OwnerScope = clientSessionId is { Length: > 0 }
            ? clientSessionId.Trim().Split(':')[0].Trim() is { Length: > 0 } owner ? owner : null
            : null,
    };
}

/// <summary>取消/等待结果（dbx <c>CancellationWaitResult</c>）：Requested=本次是否发出取消，Terminal=是否已到终态。</summary>
public readonly record struct CancellationWaitResult(bool Requested, bool Terminal);

/// <summary>一次执行登记句柄（dbx <c>RegisteredQuery</c>）：提供取消令牌，Dispose 时清理登记。</summary>
public sealed class QueryRegistration : IDisposable
{
    private readonly QueryCancelRegistry _registry;
    private readonly string _executionId;
    private readonly long _registrationId;
    private readonly CancellationTokenSource _cts;
    private bool _disposed;

    internal QueryRegistration(QueryCancelRegistry registry, string executionId, long registrationId, CancellationTokenSource cts)
    {
        _registry = registry;
        _executionId = executionId;
        _registrationId = registrationId;
        _cts = cts;
    }

    public CancellationToken Token => _cts.Token;

    /// <summary>以数据库结果标记终态并经 Dispose 交给注册表清理（成功 / 业务错误视为数据库终态，超时与取消不算）。</summary>
    public bool FinishWithDatabaseResult(Exception? error)
    {
        bool terminal = error is null
            || (error is not OperationCanceledException && error is not TimeoutException);
        _disposed = true;
        _registry.Remove(_executionId, _registrationId, terminal);
        return terminal;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _registry.Remove(_executionId, _registrationId, databaseTerminal: true);
        try { _cts.Dispose(); } catch { }
    }
}

/// <summary>运行中查询诊断（dbx <c>RunningQueryDiagnostics</c>，不含 SQL 文本）。</summary>
public sealed record RunningQueryDiagnostics(IReadOnlyList<string> ActiveExecutionIds, IReadOnlyDictionary<string, int> ActiveByConnection, int InterruptRegistrations);
