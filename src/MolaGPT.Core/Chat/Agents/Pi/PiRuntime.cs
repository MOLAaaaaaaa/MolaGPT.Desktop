using MolaGPT.Core.Runtime;

namespace MolaGPT.Core.Chat.Agents.Pi;

/// <summary>
/// The one place Pi sidecars live.
///
/// Replaces "one process per conversation", which was measured to be a bad trade:
/// each process costs ~95 MB resident and ~2.7s to boot, they share nothing, and
/// the only thing the arrangement bought was skipping a ~60ms
/// <c>switch_session</c> when returning to a chat. Five open conversations meant
/// 441 MB of Node.
///
/// So sidecars are pooled and leased instead. A lease points a process at one
/// conversation's transcript, binds the loopback shim and tool bridge to that
/// turn, and releases the process when the turn ends. The pool is capped, which
/// is what actually bounds memory — idle reclaim only decides how long an unused
/// process lingers.
///
/// Concurrency is real here: a turn can still be streaming in the background
/// while the user sends another. That is why the shim and the bridge route by the
/// leased process's own token rather than holding a single "current" target.
/// </summary>
public sealed class PiRuntime : IAsyncDisposable
{
    /// <summary>Ceiling on live sidecars, and therefore on concurrent turns. The
    /// three normal-turn permits remain available while up to eight child turns
    /// run, so a parent waiting for its child never occupies the child's slot.</summary>
    public const int DefaultMaxSidecars = 11;
    private const int MaxIdleSidecars = 2;
    private const int MaxSubagentSidecars = 8;

    /// <summary>How long an unused sidecar lingers before it is reclaimed. The pool
    /// cap bounds the worst case; this decides how quickly the common case falls
    /// back to zero.</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BackgroundIdleTimeout = TimeSpan.FromMinutes(2);

    private readonly Lazy<PiWorkLlmShim> _shim;
    private readonly Lazy<PiWorkToolBridge> _bridge;
    private readonly IActivityTracker _activity;
    private readonly Action<string>? _log;
    private readonly int _maxSidecars;

    /// <summary>Total sidecar ceiling and the split permits that keep regular turns
    /// from occupying every slot needed by a child turn.</summary>
    private readonly SemaphoreSlim _slots;
    private readonly SemaphoreSlim _turnSlots;
    private readonly SemaphoreSlim? _subagentSlots;

    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    private readonly Dictionary<string, PrewarmOperation> _prewarms = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Timer _idleSweep;
    private int _sidecarsCreated;
    private bool _background;

    /// <summary>How many sidecar processes have been started. The number to watch
    /// when asking whether something is churning them.</summary>
    public int SidecarsCreated => Volatile.Read(ref _sidecarsCreated);

    /// <summary>Live sidecar processes right now.</summary>
    public int LiveSidecars
    {
        get { lock (_gate) return _entries.Count; }
    }

    public PiRuntime(
        Action<string>? log = null,
        int maxSidecars = DefaultMaxSidecars,
        IActivityTracker? activity = null)
    {
        _log = log;
        _activity = activity ?? NullActivityTracker.Instance;
        _maxSidecars = Math.Max(1, maxSidecars);
        _slots = new SemaphoreSlim(_maxSidecars, _maxSidecars);
        var subagentSlots = Math.Min(
            MaxSubagentSidecars,
            _maxSidecars - 1);
        var turnSlots = _maxSidecars - subagentSlots;
        _turnSlots = new SemaphoreSlim(turnSlots, turnSlots);
        _subagentSlots = subagentSlots == 0 ? null : new SemaphoreSlim(subagentSlots, subagentSlots);
        _shim = new(() => new PiWorkLlmShim(log, _maxSidecars));
        _bridge = new(() => new PiWorkToolBridge(log));
        _idleSweep = new Timer(_ => SweepIdle());
    }

    /// <summary>Loopback base URL the sidecar's LLM client talks to.</summary>
    public string ShimBaseUrl => _shim.Value.BaseUrl;

    /// <summary>Loopback base URL the sidecar's tool callbacks talk to.</summary>
    public string BridgeUrl => _bridge.Value.Url;

    /// <summary>
    /// Whether sidecars may summarize their own history once the context fills up.
    ///
    /// Application-wide, and kept here rather than on a provider for two reasons:
    /// this is the object that survives a provider being re-registered, and this is
    /// where the setting gets wiped — every <see cref="AcquireAsync"/> switches the
    /// session, which resets the sidecar to Pi's default. Re-applying anywhere else
    /// means some future caller forgets and the preference lasts one turn.
    /// </summary>
    public bool AutoCompactionEnabled { get; set; } = true;

    /// <summary>Prepare one sidecar for <paramref name="spec"/> without opening a
    /// conversation or sending a model request. Concurrent callers share the same
    /// startup, and <see cref="AcquireAsync"/> waits for it instead of spawning a
    /// second process.</summary>
    public Task PrewarmAsync(PiSidecarSpec spec, CancellationToken ct = default)
    {
        PrewarmOperation operation;
        var start = false;
        lock (_gate)
        {
            if (_background) return Task.CompletedTask;
            if (_entries.Any(e => e.SpecKey == spec.Key && (e.InUse || e.Session.IsAlive)))
                return Task.CompletedTask;

            if (!_prewarms.TryGetValue(spec.Key, out operation!))
            {
                operation = new PrewarmOperation(
                    CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token));
                _prewarms.Add(spec.Key, operation);
                start = true;
            }
        }

        if (start) _ = RunPrewarmAsync(spec, operation);
        return operation.Completion.Task.WaitAsync(ct);
    }

    /// <summary>
    /// Take a sidecar for one turn on <paramref name="conversationKey"/>.
    ///
    /// Blocks while every slot is busy, which is the intended back-pressure: three
    /// turns really are in flight and a fourth process would cost more than it
    /// saves. Dispose the lease to release the slot.
    /// </summary>
    public async Task<PiTurnLease> AcquireAsync(
        PiSidecarSpec spec,
        string conversationKey,
        PiWorkLlmShim.ForwardTarget target,
        PiWorkToolBridge.TurnBinding binding,
        CancellationToken ct,
        bool subagent = false)
    {
        var classSlots = subagent
            ? _subagentSlots ?? throw new InvalidOperationException("当前 Pi 运行时没有可用的子 Agent 槽位。")
            : _turnSlots;

        var activityLease = _activity.Acquire("pi-sidecar");
        try
        {
            Task? prewarm = null;
            if (!subagent)
            {
                lock (_gate)
                {
                    if (_prewarms.TryGetValue(spec.Key, out var operation))
                        prewarm = operation.Completion.Task;
                }
            }

            if (prewarm is not null)
            {
                try
                {
                    await prewarm.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log?.Invoke("[pi-runtime] 预热失败，改由当前请求启动 sidecar：" + ex.Message);
                }
            }

            await WaitForSlotAsync(classSlots, ct).ConfigureAwait(false);
            Entry entry;
            try
            {
                entry = Claim(spec);
            }
            catch
            {
                ReleaseSlots(classSlots);
                throw;
            }

            var sessionPath = ResolveSessionPath(spec.SessionRoot, conversationKey);
            try
            {
                _shim.Value.SetTarget(entry.Token, target);
                _bridge.Value.SetBinding(entry.Token, binding);

                // Always switch, even when this process served the same conversation
                // last time: a turn that was cancelled mid-flight, or a transcript
                // rewritten underneath us by a retry, leaves the in-memory session and
                // the file disagreeing. 60ms is not worth the class of bug that
                // "optimising" it away would open.
                var wasWarm = await entry.Session.SwitchSessionAsync(sessionPath, ct).ConfigureAwait(false);

                // The switch just reset the sidecar's auto-compaction to Pi's default,
                // so the preference is re-sent here rather than anywhere the caller has
                // to remember. Sent every time and in both directions on purpose: it
                // costs one line on a live process, and skipping the "on" case would
                // make this silently wrong the day Pi's default changes.
                //
                // Best-effort: a runtime too old to know the command must not take the
                // turn down with it. Losing the preference means summarizing stays on,
                // which is the default and costs the user nothing they did not already
                // have; failing the lease would cost them the answer.
                try
                {
                    await entry.Session
                        .SetAutoCompactionAsync(AutoCompactionEnabled, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log?.Invoke("[pi-runtime] 自动压缩偏好未生效：" + ex.Message);
                }

                entry.ConversationKey = conversationKey;
                var lease = new PiTurnLease(this, entry, classSlots, wasWarm, activityLease);
                activityLease = null;
                return lease;
            }
            catch
            {
                Release(entry, classSlots);
                throw;
            }
        }
        finally
        {
            activityLease?.Dispose();
        }
    }

    private async Task WaitForSlotAsync(SemaphoreSlim classSlots, CancellationToken ct)
    {
        await classSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            classSlots.Release();
            throw;
        }
    }

    private void ReleaseSlots(SemaphoreSlim classSlots)
    {
        _slots.Release();
        classSlots.Release();
    }

    /// <summary>Drop whatever process is currently holding
    /// <paramref name="conversationKey"/>'s transcript, so the file on disk can be
    /// rewritten without a live session writing over the edit. Used by the retry
    /// path; a no-op when nothing is holding it.</summary>
    public Task EvictConversationAsync(string? conversationKey)
    {
        var key = conversationKey ?? DraftKey;
        List<Entry> victims;
        lock (_gate)
        {
            victims = _entries
                .Where(e => !e.InUse && string.Equals(e.ConversationKey, key, StringComparison.Ordinal))
                .ToList();
            foreach (var victim in victims) _entries.Remove(victim);
            if (victims.Count > 0) ScheduleIdleSweepLocked();
        }

        return Task.WhenAll(victims.Select(RetireDetachedAsync));
    }

    public const string DraftKey = "draft";

    /// <summary>Detach idle processes for this spec and retire active ones on release.
    /// Process teardown runs off the thread that updated the provider registry.</summary>
    public Task RetireSpecAsync(PiSidecarSpec spec)
    {
        var key = spec.Key;
        List<Entry> victims;
        lock (_gate)
        {
            if (_prewarms.Remove(key, out var prewarm)) prewarm.Cancellation.Cancel();

            victims = _entries.Where(e => !e.InUse && e.SpecKey == key).ToList();
            foreach (var victim in victims) _entries.Remove(victim);
            if (victims.Count > 0) ScheduleIdleSweepLocked();
            foreach (var active in _entries.Where(e => e.InUse && e.SpecKey == key))
                active.RetireOnRelease = true;
        }

        return Task.WhenAll(victims.Select(RetireDetachedAsync));
    }

    private async Task RunPrewarmAsync(PiSidecarSpec spec, PrewarmOperation operation)
    {
        using var activityLease = _activity.Acquire("pi-prewarm");
        try
        {
            await WaitForSlotAsync(_turnSlots, operation.Cancellation.Token).ConfigureAwait(false);
            Entry entry;
            try
            {
                lock (_gate)
                {
                    if (_background)
                    {
                        ReleaseSlots(_turnSlots);
                        operation.Completion.TrySetResult();
                        return;
                    }
                    entry = Claim(spec);
                }
            }
            catch
            {
                ReleaseSlots(_turnSlots);
                throw;
            }

            try
            {
                await entry.Session.WarmAsync(operation.Cancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                Release(entry, _turnSlots);
            }

            operation.Completion.TrySetResult();
        }
        catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested)
        {
            operation.Completion.TrySetCanceled(operation.Cancellation.Token);
        }
        catch (Exception ex)
        {
            operation.Completion.TrySetException(ex);
        }
        finally
        {
            lock (_gate)
            {
                if (_prewarms.TryGetValue(spec.Key, out var current)
                    && ReferenceEquals(current, operation))
                {
                    _prewarms.Remove(spec.Key);
                }
            }
            operation.Cancellation.Dispose();
        }
    }

    /// <summary>
    /// Where a conversation's transcript lives.
    ///
    /// An existing file wins whatever it is called: sessions created before the
    /// pool carry Pi's own <c>&lt;timestamp&gt;_&lt;id&gt;.jsonl</c> naming, and
    /// picking a fresh name for them would silently strand the history. New
    /// conversations get a deterministic name instead, so nothing has to be
    /// discovered later.
    /// </summary>
    internal static string ResolveSessionPath(string sessionRoot, string conversationKey)
    {
        var id = PiWorkProvider.SanitizeSessionId(conversationKey);
        var existing = FindExistingSessionFile(sessionRoot, id);
        return existing ?? Path.Combine(sessionRoot, id + ".jsonl");
    }

    private static string? FindExistingSessionFile(string sessionRoot, string sanitizedId)
    {
        if (string.IsNullOrWhiteSpace(sessionRoot) || !Directory.Exists(sessionRoot)) return null;

        try
        {
            return Directory.EnumerateFiles(sessionRoot, "*.jsonl", SearchOption.AllDirectories)
                .Where(f => Path.GetFileNameWithoutExtension(f).Contains(sanitizedId, StringComparison.Ordinal))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Pick a free sidecar of the right shape, reviving or spawning one as
    /// needed. Runs under the slot semaphore, so at least one entry is always
    /// obtainable without waiting.</summary>
    private Entry Claim(PiSidecarSpec spec)
    {
        lock (_gate)
        {
            // Prefer a process already shaped for this provider…
            var reusable = _entries.FirstOrDefault(e =>
                !e.InUse && e.SpecKey == spec.Key && e.Session.IsAlive);
            if (reusable is not null)
            {
                reusable.InUse = true;
                ScheduleIdleSweepLocked();
                return reusable;
            }

            // …then a dead one of the right shape, which respawns on first use.
            var stale = _entries.FirstOrDefault(e => !e.InUse && e.SpecKey == spec.Key);
            if (stale is not null)
            {
                stale.InUse = true;
                ScheduleIdleSweepLocked();
                return stale;
            }

            if (_entries.Count >= _maxSidecars)
            {
                // The slot semaphore guarantees a free entry exists; it just belongs
                // to another provider. Trading it costs a boot, which is why the cap
                // is a ceiling rather than a target.
                var evictable = _entries
                    .Where(e => !e.InUse)
                    .OrderBy(e => e.LastUsedTick)
                    .FirstOrDefault()
                    ?? throw new InvalidOperationException("Pi 运行时没有可用的 sidecar 槽位。");

                _entries.Remove(evictable);
                ScheduleIdleSweepLocked();
                _ = RetireDetachedAsync(evictable);
            }

            var token = PiWorkLlmShim.NewSidecarToken();
            var entry = new Entry
            {
                Token = token,
                SpecKey = spec.Key,
                Session = new PiSidecarSession(spec.ToLaunchOptions(_shim.Value.BaseUrl, token, _bridge.Value.Url), _log),
                InUse = true,
            };
            _entries.Add(entry);
            Interlocked.Increment(ref _sidecarsCreated);
            return entry;
        }
    }

    private void Release(Entry entry, SemaphoreSlim classSlots)
    {
        _shim.Value.SetTarget(entry.Token, null);
        _bridge.Value.SetBinding(entry.Token, null);
        Entry? victim = null;
        lock (_gate)
        {
            entry.InUse = false;
            entry.LastUsedTick = Environment.TickCount64;
            if (entry.RetireOnRelease || (_background && entry.ConversationKey is null))
            {
                victim = entry;
            }
            else if (_entries.Count(e => !e.InUse) > MaxIdleSidecars)
            {
                victim = _entries.Where(e => !e.InUse).MinBy(e => e.LastUsedTick);
            }
            if (victim is not null) _entries.Remove(victim);
            ScheduleIdleSweepLocked();
        }
        ReleaseSlots(classSlots);
        if (victim is not null) _ = RetireDetachedAsync(victim);
    }

    internal void ReleaseLease(Entry entry, SemaphoreSlim classSlots) => Release(entry, classSlots);

    /// <summary>隐藏窗口时释放当前空闲 sidecar；后台任务结束后保留短暂复用时间。</summary>
    public void SetBackgroundMode(bool background)
    {
        List<Entry> victims;
        lock (_gate)
        {
            _background = background;
            victims = background ? _entries.Where(e => !e.InUse).ToList() : [];
            foreach (var victim in victims) _entries.Remove(victim);
            ScheduleIdleSweepLocked();
        }

        foreach (var victim in victims)
        {
            _log?.Invoke($"[pi-runtime] 后台回收空闲 sidecar（{victim.ConversationKey ?? "未使用"}）");
            _ = RetireDetachedAsync(victim);
        }
    }

    // No periodic wake-ups when the pool is empty or every sidecar is busy.
    private void ScheduleIdleSweepLocked()
    {
        if (_lifetimeCts.IsCancellationRequested) return;
        var oldest = long.MaxValue;
        foreach (var entry in _entries)
            if (!entry.InUse) oldest = Math.Min(oldest, entry.LastUsedTick);
        _idleSweep.Change(oldest == long.MaxValue ? Timeout.Infinite
            : Math.Max(1, oldest + IdleTimeoutMs - Environment.TickCount64), Timeout.Infinite);
    }

    private long IdleTimeoutMs => (long)(_background ? BackgroundIdleTimeout : IdleTimeout).TotalMilliseconds;

    private void SweepIdle()
    {
        List<Entry> victims;
        lock (_gate)
        {
            var cutoff = Environment.TickCount64 - IdleTimeoutMs;
            victims = _entries.Where(e => !e.InUse && e.LastUsedTick <= cutoff).ToList();
            foreach (var victim in victims) _entries.Remove(victim);
            ScheduleIdleSweepLocked();
        }

        foreach (var victim in victims)
        {
            _log?.Invoke($"[pi-runtime] 回收空闲 sidecar（{victim.ConversationKey ?? "未使用"}）");
            _ = RetireDetachedAsync(victim);
        }
    }

    /// <summary>Tear a sidecar down without blocking the caller. Teardown must never
    /// hold up the turn that displaced it.</summary>
    private Task RetireDetachedAsync(Entry entry)
    {
        _shim.Value.SetTarget(entry.Token, null);
        _bridge.Value.SetBinding(entry.Token, null);
        return Task.Run(async () =>
        {
            try { await entry.Session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { _log?.Invoke("[pi-runtime] 回收失败：" + ex.Message); }
        });
    }

    public async ValueTask DisposeAsync()
    {
        _lifetimeCts.Cancel();
        Task[] prewarms;
        lock (_gate)
        {
            foreach (var operation in _prewarms.Values) operation.Cancellation.Cancel();
            prewarms = _prewarms.Values.Select(operation => operation.Completion.Task).ToArray();
        }
        try { await Task.WhenAll(prewarms).ConfigureAwait(false); }
        catch { /* shutdown */ }

        await _idleSweep.DisposeAsync().ConfigureAwait(false);

        List<Entry> all;
        lock (_gate)
        {
            all = [.. _entries];
            _entries.Clear();
        }
        foreach (var entry in all)
        {
            try { await entry.Session.DisposeAsync().ConfigureAwait(false); }
            catch { /* best effort */ }
        }

        if (_bridge.IsValueCreated) _bridge.Value.Dispose();
        if (_shim.IsValueCreated) _shim.Value.Dispose();
        _slots.Dispose();
        _turnSlots.Dispose();
        _subagentSlots?.Dispose();
        _lifetimeCts.Dispose();
    }

    internal sealed class Entry
    {
        public required string Token { get; init; }
        public required string SpecKey { get; init; }
        public required PiSidecarSession Session { get; init; }
        public bool InUse { get; set; }
        public bool RetireOnRelease { get; set; }
        public string? ConversationKey { get; set; }
        public long LastUsedTick { get; set; } = Environment.TickCount64;
    }

    private sealed class PrewarmOperation(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>
/// A sidecar held for the duration of one turn. Disposing it returns the process
/// to the pool and unbinds the loopback routes — which is what stops a late tool
/// callback from a cancelled turn reaching the next conversation's tool host.
/// </summary>
public sealed class PiTurnLease : IAsyncDisposable
{
    private readonly PiRuntime _runtime;
    private readonly PiRuntime.Entry _entry;
    private readonly SemaphoreSlim _classSlots;
    private readonly IDisposable? _activityLease;
    private int _released;

    internal PiTurnLease(
        PiRuntime runtime,
        PiRuntime.Entry entry,
        SemaphoreSlim classSlots,
        bool wasWarm,
        IDisposable? activityLease = null)
    {
        _runtime = runtime;
        _entry = entry;
        _classSlots = classSlots;
        WasWarm = wasWarm;
        _activityLease = activityLease;
    }

    public PiSidecarSession Session => _entry.Session;

    /// <summary>False when this turn had to boot the process. The caller surfaces
    /// that as a status line, because ~2.7s of Node startup looks like the model
    /// being slow otherwise.</summary>
    public bool WasWarm { get; }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            try { _runtime.ReleaseLease(_entry, _classSlots); }
            finally { _activityLease?.Dispose(); }
        }
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Everything baked into a sidecar process at spawn — that is, everything that
/// forces a new process rather than a <c>set_model</c> or a
/// <c>switch_session</c>. Two providers with the same <see cref="Key"/> can share
/// one process.
/// </summary>
public sealed record PiSidecarSpec(
    string ProviderId,
    string NodePath,
    string CliJsPath,
    string ExtensionPath,
    string WorkingDirectory,
    string SessionRoot,
    string ModelsJson,
    string DefaultModelId,
    string DefaultApi,
    bool AuthHeader)
{
    /// <summary>Pool partition. The endpoint and the credential are deliberately
    /// absent: the shim supplies both per turn, so a rotating account token or a
    /// re-keyed provider never costs a respawn.</summary>
    public string Key =>
        $"{ProviderId}|{NodePath}|{CliJsPath}|{ExtensionPath}|{WorkingDirectory}|{SessionRoot}|" +
        $"{DefaultModelId}|{DefaultApi}|{AuthHeader}|{ModelsJson}";

    internal PiSidecarLaunchOptions ToLaunchOptions(string shimBaseUrl, string token, string bridgeUrl) =>
        new(NodePath,
            CliJsPath,
            ExtensionPath,
            WorkingDirectory,
            SessionRoot,
            shimBaseUrl,
            token,
            DefaultModelId,
            DefaultApi,
            AuthHeader,
            bridgeUrl,
            token,
            ModelsJson,
            AgentDirectory);

    /// <summary>Pi's config directory, beside the transcripts. Derived rather than
    /// passed so every spec shares one: it holds settings, not anything per provider.</summary>
    private string AgentDirectory =>
        Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(SessionRoot))!, "pi-agent");
}
