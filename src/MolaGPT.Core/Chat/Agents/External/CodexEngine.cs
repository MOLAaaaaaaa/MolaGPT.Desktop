using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>
/// Codex through its app-server. One process serves every conversation, each on a
/// thread of its own.
/// </summary>
internal sealed class CodexEngine : IExternalAgentEngine
{
    public Task<IReadOnlyList<JsonObject>> ListChildrenAsync(string parentId, string folder, CancellationToken ct) =>
        ListChildrenAsync(parentId, ct);
    public Task<(IReadOnlyList<ExternalAgentHistoryMessage> Messages, string? Status)> ReadChildAsync(
        string parentId, string folder, string id, CancellationToken ct) => ReadChildAsync(parentId, id, ct);
    public async Task<(string? SessionId, ClaudeFork? PendingFork)> ForkAsync(string folder, string sessionId,
        ClaudeFork? pending, IReadOnlyList<string> prompts, bool retry, CancellationToken ct, string? messageId = null) =>
        (await ForkAsync(sessionId, prompts, retry, ct).ConfigureAwait(false), null);

    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(10);
    private const string AnswerPrefix = "molagpt-answer-";
    private const string PlanPrefix = "molagpt-plan-";
    private const string ImplementPlan = "Implement the plan.";
    private static readonly TimeSpan OutputInterval = TimeSpan.FromMilliseconds(400);

    private readonly SemaphoreSlim _starting = new(1, 1);
    private readonly ConcurrentDictionary<string, Turn> _turns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _parents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, JsonObject?> _shellOverrides = new(StringComparer.Ordinal);
    private readonly Timer _idle;
    private CodexAppServer? _server;
    private int _users;
    private int _disposed;
    private volatile bool _background;

    public void SetBackgroundMode(bool background)
    {
        _background = background;
        if (background) ScheduleIdle(TimeSpan.Zero);
    }

    private void ScheduleIdle(TimeSpan delay)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _idle.Change(delay, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }
    }

    public CodexEngine() => _idle = new Timer(_ => _ = StopWhenIdleAsync());

    /// <summary>The turn in progress on one thread.</summary>
    private sealed class Turn(ExternalAgentRun run, string threadId, CancellationToken questionToken)
    {
        public ExternalAgentRun Run => run;
        public string ThreadId => threadId;
        public string? Id;
        public string? MessageId;
        /// <summary>The part of the reasoning last written to.</summary>
        public (string? Item, long? Index) Passage;
        public string? Plan;
        public readonly List<UserQuestion> Questions = [];
        public CancellationToken QuestionToken => questionToken;
        public readonly List<Task<JsonArray>> Replies = [];
        public readonly ConcurrentDictionary<string, string> ChildTools = new();
        public readonly ConcurrentDictionary<string, string> ChildLabels = new();
        public readonly ConcurrentDictionary<string, string> RunningChildren = new();
        public string PendingEcho = "";
        public int PromptTokens, CompletionTokens, CachedTokens;
        public readonly TaskCompletionSource<JsonElement> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly HashSet<string> Streamed = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, JsonElement> Items = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, InjectedMessageDelta> Steers = new(StringComparer.Ordinal);
        public readonly Dictionary<string, (StringBuilder Text, DateTime Shown)> Output = new(StringComparer.Ordinal);
    }

    // ---- process ---------------------------------------------------------------------

    /// <summary>Use the running server, starting it if need be. It is not stopped for
    /// being idle until the lease is returned.</summary>
    private async Task<Lease> RentAsync(CancellationToken ct, bool probe = false)
    {
        await _starting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_server is not { IsRunning: true })
            {
                if (_server is { } dead) await dead.DisposeAsync().ConfigureAwait(false);
                _shellOverrides.Clear();
                var path = ExternalAgentLocator.Find(ExternalAgentKind.Codex) ?? throw new ExternalAgentException("未安装 Codex。");
                _server = await CodexAppServer.StartAsync(path, OnNotification, OnRequestAsync, ct).ConfigureAwait(false);
            }
            Interlocked.Increment(ref _users);
            return new Lease(this, _server, probe);
        }
        finally { _starting.Release(); }
    }

    private sealed class Lease(CodexEngine engine, CodexAppServer server, bool probe) : IDisposable
    {
        public CodexAppServer Server => server;

        public void Dispose()
        {
            if (Interlocked.Decrement(ref engine._users) == 0)
                engine.ScheduleIdle(engine._background ? TimeSpan.Zero : probe ? TimeSpan.FromSeconds(20) : IdleLimit);
        }
    }

    private async Task StopWhenIdleAsync()
    {
        await _starting.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_users > 0 || _server is not { } server) return;
            _server = null;
            await server.DisposeAsync().ConfigureAwait(false);
        }
        finally { _starting.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _idle.DisposeAsync().ConfigureAwait(false);
        await _starting.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_server is { } server) await server.DisposeAsync().ConfigureAwait(false);
            _server = null;
        }
        finally { _starting.Release(); }
    }

    public async Task<(ExternalAgentStatus Status, IReadOnlyList<ProviderModel> Models)> ProbeAsync(CancellationToken ct)
    {
        if (ExternalAgentLocator.Find(ExternalAgentKind.Codex) is not { } path)
            return (new(ExternalAgentAvailability.NotInstalled), []);
        using var lease = await RentAsync(ct, probe: true).ConfigureAwait(false);
        var account = await lease.Server.CallAsync("account/read", [], ct).ConfigureAwait(false);
        var signedOut = account.Obj("account") is null && account.True("requiresOpenaiAuth");
        var status = new ExternalAgentStatus(
            signedOut ? ExternalAgentAvailability.SignedOut : ExternalAgentAvailability.Ready, lease.Server.Version, path);
        if (signedOut) return (status, []);

        var config = (await lease.Server.CallAsync("config/read", [], ct).ConfigureAwait(false)).Obj("config") ?? default;
        var own = config.Str("model");
        var models = new List<ProviderModel>();
        string? cursor = null;
        do
        {
            var page = await lease.Server.CallAsync("model/list", cursor is null ? [] : new() { ["cursor"] = cursor }, ct).ConfigureAwait(false);
            if (page.Array("data") is { } data)
                foreach (var model in data.EnumerateArray())
                {
                    if (model.True("hidden") || model.Str("model") is not { } id) continue;
                    models.Add(ToModel(id, model, config.Str("model_reasoning_effort")));
                    if (model.True("isDefault")) own ??= id;
                }
            cursor = page.Str("nextCursor");
        } while (cursor is not null);
        return (status, ExternalAgentProvider.StartingWith(own, models));
    }

    private static ProviderModel ToModel(string id, JsonElement model, string? configuredEffort)
    {
        var efforts = model.Array("supportedReasoningEfforts")?.EnumerateArray()
            .Select(e => e.Str("reasoningEffort")).OfType<string>().ToArray() ?? [];
        return new ProviderModel(id, model.Str("displayName") ?? id,
            SupportsVision: true, SupportsReasoningEffort: efforts.Length > 0,
            Description: model.Str("description"),
            ThinkingConfig: ExternalAgentProvider.Efforts(ThinkingParamKind.OpenAiReasoningEffort, efforts,
                efforts.Contains(configuredEffort) ? configuredEffort : model.Str("defaultReasoningEffort")));
    }

    // ---- running a turn ----------------------------------------------------------------

    public async Task RunAsync(ExternalAgentRun run, CancellationToken ct)
    {
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        var server = lease.Server;
        if (run.Options.SessionId is { } id && _turns.ContainsKey(id))
            throw new ExternalAgentException("Codex 上一轮尚未结束。");
        var thread = await OpenThreadAsync(server, run, run.Options.SessionId, ct).ConfigureAwait(false);

        var input = run.Input;
        string? answerId = null;
        while (true)
        {
            // A queued message or an approved plan may start with a different sandbox.
            var mode = run.Mode;
            if ((thread.Workspace is null) != (mode == ToolPermissionMode.FullAccess))
            {
                thread = await OpenThreadAsync(server, run, thread.Id, ct).ConfigureAwait(false);
                continue;
            }
            var threadId = thread.Id;
            using var questions = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var turn = new Turn(run, threadId, questions.Token);
            if (!_turns.TryAdd(threadId, turn)) throw new ExternalAgentException("此会话正在另一个对话中运行。");
            JsonElement finished;
            try
            {
                finished = await RunTurnAsync(server, turn, input, thread, mode, answerId, ct).ConfigureAwait(false);
                if (finished.Str("status") == "completed" && !turn.RunningChildren.IsEmpty)
                    await FinishChildrenAsync(server, turn, ct).ConfigureAwait(false);
                answerId = null;
            }
            catch
            {
                await questions.CancelAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested && server.IsRunning && !turn.RunningChildren.IsEmpty)
                {
                    using var timeout = new CancellationTokenSource(StopLimit);
                    await FinishChildrenAsync(server, turn, timeout.Token, stop: true).ConfigureAwait(false);
                }
                throw;
            }
            finally
            {
                if (run.Stopping && !turn.Finished.Task.IsCompleted && server.IsRunning)
                    _ = ReleaseAfterStopAsync(server, turn);
                else
                    _turns.TryRemove(threadId, out _);
            }

            run.Emit(new ChatChunk(Usage: new Usage(turn.PromptTokens, turn.CompletionTokens,
                turn.PromptTokens + turn.CompletionTokens, turn.CachedTokens)));
            if (finished.Str("status") != "completed") await questions.CancelAsync().ConfigureAwait(false);
            if (finished.Str("status") == "failed") throw Failure(finished.Obj("error"));

            // Answers that missed the live turn continue on this thread. In plan
            // mode the user must still decide on any plan produced in the meantime.
            string? reply = null;
            if (turn.Replies.Count > 0 && finished.Str("status") == "completed")
            {
                var groups = await Task.WhenAll(turn.Replies).ConfigureAwait(false);
                var answers = new JsonArray(groups.SelectMany(group => group).Select(a => a!.DeepClone()).ToArray());
                if (answers.Count > 0) reply = FormatReplies(answers);
            }
            if (turn.Plan is { } plan && finished.Str("status") == "completed")
            {
                if (await DecidePlanAsync(run, turn, plan, ct).ConfigureAwait(false) is { } next)
                {
                    input = reply is null ? next : new($"{reply}\n\n{next.Text}", []);
                    if (!run.PlanMode)
                    {
                        answerId = PlanPrefix + turn.Id;
                        if (run.Options.Mcp is { } mcp)
                        {
                            mcp.ApprovePlan();
                            thread = await OpenThreadAsync(server, run, thread.Id, ct).ConfigureAwait(false);
                        }
                    }
                    continue;
                }
            }
            else if (reply is not null)
            {
                input = new(reply, []);
                answerId = AnswerPrefix + turn.Id;
                continue;
            }
            if (run.NextOrSettle() is not { } queued) break;
            run.Injected(queued);
            input = new(queued.Text, []);
        }
    }

    // Keep the thread subscribed while a native child is still working. Normally
    // subAgentActivity closes it. A child may also finish after the parent's result
    // without another item on the parent, so check just its latest turn locally.
    private static async Task FinishChildrenAsync(CodexAppServer server, Turn turn, CancellationToken ct, bool stop = false)
    {
        var failures = new Dictionary<string, int>();
        var observed = new Dictionary<string, (string? Turn, int Count, long Since)>();
        var warned = new HashSet<string>();
        using var prompt = new ChildWaitPrompt();
        while (!turn.RunningChildren.IsEmpty)
        {
            if (prompt.Child is { } asked && !turn.RunningChildren.ContainsKey(asked)) prompt.Clear();
            foreach (var (child, toolId) in turn.RunningChildren)
            {
                // Bound the status request, not the lifetime of a working agent.
                JsonElement latest = default;
                string status;
                try
                {
                    using var query = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    query.CancelAfter(StopLimit);
                    var page = await server.CallAsync("thread/turns/list", new()
                    {
                        ["threadId"] = child, ["limit"] = 1
                    }, query.Token).ConfigureAwait(false);
                    if (page.Array("data") is not { } data || data.GetArrayLength() == 0)
                        throw new ExternalAgentException("Codex 未返回子代理状态。");
                    latest = data[0];
                    status = latest.Str("status") switch
                    {
                        "completed" => "completed", "failed" => "failed", "interrupted" => "stopped",
                        "inProgress" => "running", _ => throw new ExternalAgentException("Codex 子代理状态未知。")
                    };
                    failures.Remove(child);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is ExternalAgentException or OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceWarning("Codex child status: {0}", ex.Message);
                    if (stop) continue;
                    failures[child] = failures.GetValueOrDefault(child) + 1;
                    if (failures[child] < 3 && server.IsRunning) continue;
                    status = "unknown";
                }
                if (status == "running")
                {
                    var id = latest.Str("id");
                    var count = latest.Array("items")?.GetArrayLength() ?? 0;
                    if (!observed.TryGetValue(child, out var last) || last.Turn != id || last.Count != count)
                    {
                        if (prompt.Child == child) prompt.Clear();
                        warned.Remove(child);
                        observed[child] = (id, count, Environment.TickCount64);
                    }
                    else if (!stop && turn.RunningChildren.ContainsKey(child))
                    {
                        var elapsed = Environment.TickCount64 - last.Since;
                        if (elapsed >= 300_000 && warned.Add(child))
                            turn.Run.Emit(new ChatChunk(Pending: new("等待 Codex 子代理", "最近 5 分钟没有新的进度记录。")));
                        if (elapsed >= 900_000 && id is not null && prompt.Child is null)
                            prompt.Ask(turn, child, ct);
                        if (prompt.Child == child && prompt.Answered)
                        {
                            await prompt.ApplyAsync(server, turn, child, id!, ct).ConfigureAwait(false);
                            observed[child] = (id, count, Environment.TickCount64);
                        }
                    }
                    if (stop && turn.RunningChildren.ContainsKey(child))
                        await server.CallAsync("turn/interrupt", new() { ["threadId"] = child, ["turnId"] = latest.Str("id") }, ct)
                            .ConfigureAwait(false);
                    continue;
                }
                if (prompt.Child == child) prompt.Clear();
                if (!turn.RunningChildren.TryRemove(child, out _)) continue;
                var info = new JsonObject
                {
                    ["id"] = child, ["tool_id"] = toolId, ["status"] = status,
                    ["ended_at"] = (status == "unknown" ? null : latest.Long("completedAt") * 1000)
                        ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                turn.Run.Emit(new ChatChunk(Tool: new ToolCallDelta(toolId, AgentTools.Task, status == "stopped" ? "cancelled" : status),
                    Subagents: new JsonObject { ["batch"] = "codex:" + turn.ThreadId, ["agents"] = new JsonArray(info) }));
            }
            if (stop || turn.RunningChildren.IsEmpty) return;
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
    }

    // Keep polling while the question is open. A new child turn or fresh progress
    // cancels the question before its answer can interrupt a different operation.
    private sealed class ChildWaitPrompt : IDisposable
    {
        private CancellationTokenSource? _cancel;
        private Task<UserQuestionResult>? _answer;
        public string? Child { get; private set; }
        public bool Answered => _answer is { IsCompleted: true };

        public void Ask(Turn turn, string child, CancellationToken ct)
        {
            Child = child;
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var label = turn.ChildLabels.GetValueOrDefault(child, "Codex " + child[..Math.Min(8, child.Length)]);
            _answer = turn.Run.AskAsync($"codex-wait-{Guid.NewGuid():N}",
                [new("wait", $"子代理「{label}」已 15 分钟没有新进展。是否继续等待？", null,
                    [new("wait", "继续等待"), new("stop", "停止该子代理")])], _cancel.Token);
        }

        public async Task ApplyAsync(CodexAppServer server, Turn turn, string child, string id, CancellationToken ct)
        {
            try
            {
                var result = await _answer!.ConfigureAwait(false);
                if (!result.Answers.Any(a => a.Status == UserQuestionAnswerStatus.Answered && a.SelectedIds.Contains("stop"))
                    || !turn.RunningChildren.ContainsKey(child)) return;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(StopLimit);
                await server.CallAsync("turn/interrupt", new() { ["threadId"] = child, ["turnId"] = id }, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is ExternalAgentException or OperationCanceledException or UserQuestionPendingException)
            {
                turn.Run.Emit(new ChatChunk(Pending: new("正在复查子代理状态", ex.Message)));
            }
            finally { Clear(); }
        }

        public void Clear()
        {
            _cancel?.Cancel();
            _cancel?.Dispose();
            _cancel = null;
            Child = null;
            _answer = null;
        }

        public void Dispose() => Clear();
    }

    // Other conversations share this process. Keep the thread reserved after an
    // unconfirmed interrupt until Codex reports its end or the process exits.
    private async Task ReleaseAfterStopAsync(CodexAppServer server, Turn turn)
    {
        await Task.WhenAny(turn.Finished.Task, server.Exited).ConfigureAwait(false);
        _turns.TryRemove(new(turn.ThreadId, turn));
    }

    private sealed record OpenThread(string Id, string Model, string? Effort, JsonObject? Workspace);

    private async Task<OpenThread> OpenThreadAsync(
        CodexAppServer server, ExternalAgentRun run, string? sessionId, CancellationToken ct)
    {
        var mode = run.Mode;
        JsonObject? workspace = null, overrides = null;
        if (mode != ToolPermissionMode.FullAccess)
        {
            var read = await server.CallAsync("config/read", new() { ["cwd"] = run.Options.WorkingDirectory }, ct).ConfigureAwait(false);
            var config = read.Obj("config") ?? default;
            var configured = config.Obj("sandbox_workspace_write") ?? default;
            workspace = WorkspaceSandbox(configured);
            if (OperatingSystem.IsWindows() && !configured.True("network_access"))
                overrides = OfflineShellOverrides(config);
        }
        var parameters = new JsonObject
        {
            ["cwd"] = run.Options.WorkingDirectory,
            ["approvalPolicy"] = ApprovalPolicy(mode),
            ["approvalsReviewer"] = Reviewer(mode),
            ["sandbox"] = workspace is null ? "danger-full-access" : "workspace-write"
        };
        if (run.ModelId != ExternalAgents.DefaultModelId) parameters["model"] = run.ModelId;
        if (run.Options.Mcp is { } mcp)
        {
            overrides ??= new();
            var tools = new JsonObject();
            foreach (var tool in mcp.Tools)
                tools[tool] = new JsonObject { ["approval_mode"] = "approve" };
            overrides["mcp_servers.molagpt"] = new JsonObject
            {
                ["url"] = mcp.Url, ["http_headers"] = mcp.Headers, ["tools"] = tools,
                ["enabled_tools"] = JsonSerializer.SerializeToNode(mcp.Tools)
            };
        }
        if (overrides is not null) parameters["config"] = overrides;

        if (sessionId is not null)
        {
            parameters["threadId"] = sessionId;
            parameters["excludeTurns"] = true;
            // A subscribed thread ignores config on resume. Release only this idle
            // thread when switching its shell environment, including back to full access.
            if (_shellOverrides.TryGetValue(sessionId, out var previous) && !JsonNode.DeepEquals(previous, overrides))
            {
                await server.CallAsync("thread/unsubscribe", new() { ["threadId"] = sessionId }, ct).ConfigureAwait(false);
                parameters["config"] ??= new JsonObject();
            }
        }
        JsonElement opened;
        try
        {
            opened = await server.CallAsync(sessionId is null ? "thread/start" : "thread/resume", parameters, ct).ConfigureAwait(false);
        }
        catch (ExternalAgentException ex) when (sessionId is not null)
        {
            throw new ExternalAgentException("无法接续原会话：" + ex.Message, ex);
        }
        var threadId = opened.Obj("thread")?.Str("id") ?? throw new ExternalAgentException("Codex 没有返回会话。");
        _shellOverrides[threadId] = overrides;
        if (sessionId is null) run.State(new(SessionId: threadId));
        // Every turn states the effort, and stating none would drop the configured one.
        // A warm resume can report the previous model even when a new one was requested.
        var model = run.ModelId == ExternalAgents.DefaultModelId ? opened.Str("model") ?? run.ModelId : run.ModelId;
        return new(threadId, model, run.Effort ?? opened.Str("reasoningEffort"), workspace);
    }

    private static string ApprovalPolicy(ToolPermissionMode mode) => mode == ToolPermissionMode.FullAccess ? "never" : "on-request";
    private static string Reviewer(ToolPermissionMode mode) => mode == ToolPermissionMode.AutoReview ? "auto_review" : "user";

    private static string CodexHome => Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } configured
        ? configured : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    // An offline Windows sandbox with no proxy ports cannot use the host's loopback
    // proxy. Passing it to the shell makes Codex try to reprovision the firewall
    // before each command. Leave the app-server's own model connection untouched.
    private static JsonObject? OfflineShellOverrides(JsonElement config)
    {
        if (config.Obj("windows")?.Str("sandbox") != "elevated") return null;
        var settings = config.Obj("shell_environment_policy")?.Obj("set") ?? default;
        var overrides = new JsonObject();
        foreach (var key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "WS_PROXY", "WSS_PROXY" })
        {
            var lower = key.ToLowerInvariant();
            var name = settings.Str(lower) is not null ? lower : key;
            var value = settings.Str(name) ?? Environment.GetEnvironmentVariable(name);
            if (Uri.TryCreate(value, UriKind.Absolute, out var proxy) && proxy.IsLoopback && proxy.Port > 0)
                overrides[$"shell_environment_policy.set.{name}"] = "";
        }
        if (overrides.Count == 0) return null;
        var marker = Path.Combine(CodexHome, ".sandbox", "setup_marker.json");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(marker));
            return doc.RootElement.Array("proxy_ports")?.GetArrayLength() == 0 && !doc.RootElement.True("allow_local_binding")
                ? overrides : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Let Codex handle initial setup or an unreadable marker itself.
            return null;
        }
    }

    /// <summary>Writing inside the project, with what the user's own Codex configuration adds.</summary>
    private static JsonObject WorkspaceSandbox(JsonElement configured) =>
        new()
        {
            ["type"] = "workspaceWrite",
            ["writableRoots"] = configured.Array("writable_roots") is { } roots ? JsonNode.Parse(roots.GetRawText()) : new JsonArray(),
            ["networkAccess"] = configured.True("network_access"),
            ["excludeTmpdirEnvVar"] = configured.True("exclude_tmpdir_env_var"),
            ["excludeSlashTmp"] = configured.True("exclude_slash_tmp")
        };

    private static async Task<JsonElement> RunTurnAsync(
        CodexAppServer server, Turn turn, AgentInput input, OpenThread thread, ToolPermissionMode mode, string? answerId, CancellationToken ct)
    {
        var run = turn.Run;
        var parameters = new JsonObject
        {
            ["threadId"] = turn.ThreadId,
            ["input"] = Input(input),
            ["summary"] = "auto",
            ["approvalPolicy"] = ApprovalPolicy(mode),
            ["approvalsReviewer"] = Reviewer(mode),
            // Kept on the thread between turns, so leaving plan mode has to be said too.
            ["collaborationMode"] = new JsonObject
            {
                ["mode"] = run.PlanMode ? "plan" : "default",
                ["settings"] = new JsonObject { ["model"] = thread.Model, ["reasoning_effort"] = thread.Effort, ["developer_instructions"] = null }
            }
        };
        if (answerId != null) parameters["clientUserMessageId"] = answerId;
        // Kept on the thread as well: left out after a turn with full access, the next
        // one would still run without a sandbox.
        parameters["sandboxPolicy"] = thread.Workspace?.DeepClone() ?? new JsonObject { ["type"] = "dangerFullAccess" };

        ct.ThrowIfCancellationRequested();
        var started = await server.CallAsync("turn/start", parameters, CancellationToken.None).ConfigureAwait(false);
        turn.Id = started.Obj("turn")?.Str("id") ?? throw new ExternalAgentException("Codex 未返回轮次标识。");

        var over = Task.WhenAny(turn.Finished.Task, server.Exited);
        try
        {
            await over.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            run.Stopping = true;
            using var timeout = new CancellationTokenSource(StopLimit);
            var interrupt = server.CallAsync("turn/interrupt",
                new() { ["threadId"] = turn.ThreadId, ["turnId"] = turn.Id }, timeout.Token);
            try
            {
                // An RPC reply alone does not settle the turn. Completion may also
                // arrive before the reply, or race a refusal for an already ended turn.
                if (await Task.WhenAny(interrupt, over).WaitAsync(timeout.Token).ConfigureAwait(false) == interrupt)
                {
                    await interrupt.ConfigureAwait(false);
                    await over.WaitAsync(timeout.Token).ConfigureAwait(false);
                }
                else await timeout.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ExternalAgentException)
            {
                if (!turn.Finished.Task.IsCompleted && server.IsRunning)
                    throw new ExternalAgentException("未能确认 Codex 已停止，任务可能仍在运行。", ex);
            }
            throw;
        }
        if (!turn.Finished.Task.IsCompleted) throw new ExternalAgentException("Codex 已退出。");
        return await turn.Finished.Task.ConfigureAwait(false);
    }

    private static JsonArray Input(AgentInput input)
    {
        var items = new JsonArray();
        if (input.Text.Length > 0) items.Add(new JsonObject { ["type"] = "text", ["text"] = input.Text });
        foreach (var image in input.Images)
            items.Add(new JsonObject
            {
                ["type"] = "image",
                ["url"] = $"data:{image.MimeType};base64,{Convert.ToBase64String(image.Bytes)}"
            });
        return items;
    }

    private static Exception Failure(JsonElement? error)
    {
        var unauthorized = error is { } value && value.TryGetProperty("codexErrorInfo", out var info)
            && info.ValueKind == JsonValueKind.String && info.GetString() == "unauthorized";
        return new ExternalAgentException(unauthorized
            ? "Codex 未登录或登录已失效，请在终端运行 codex login。"
            : error?.Str("message") ?? "Codex 未能完成这一轮。");
    }

    /// <summary>The plan is on screen; ask what to do with it. Returns the message that
    /// carries on, or null to leave it at that.</summary>
    private static async Task<AgentInput?> DecidePlanAsync(ExternalAgentRun run, Turn turn, string plan, CancellationToken ct)
    {
        var answer = await run.ApproveAsync(new(
            $"plan-{turn.Id}", run.ConversationId, AgentApprovalKind.Plan, run.AgentName, Plan: plan), ct).ConfigureAwait(false);
        switch (answer.Decision)
        {
            case AgentApprovalDecision.ApprovePlan or AgentApprovalDecision.ApprovePlanAutoReview:
                run.PlanMode = false;
                run.Mode = answer.Decision == AgentApprovalDecision.ApprovePlan ? ToolPermissionMode.Approval : ToolPermissionMode.AutoReview;
                run.State(new(ApprovalMode: run.Mode, PlanMode: false));
                return new(ImplementPlan, []);
            case AgentApprovalDecision.Deny when !string.IsNullOrWhiteSpace(answer.Note):
                run.Injected(new(answer.Note.Trim()));
                return new(answer.Note.Trim(), []);
            default:
                return null;
        }
    }

    // ---- mid-run -----------------------------------------------------------------------

    private Turn? TurnOf(ExternalAgentRun run) => _turns.Values.FirstOrDefault(t => ReferenceEquals(t.Run, run));

    public void Steer(ExternalAgentRun run, InjectedMessageDelta message)
    {
        if (!run.Stopping && TurnOf(run) is { Id: not null } turn && !turn.Finished.Task.IsCompleted
            && _server is { } server) _ = SteerAsync(server, turn, message);
        else run.TryQueue(message, steer: true);
    }

    private static async Task SteerAsync(CodexAppServer server, Turn turn, InjectedMessageDelta message)
    {
        var id = message.Id ?? Guid.NewGuid().ToString();
        turn.Steers[id] = message;
        try
        {
            await server.CallAsync("turn/steer", new()
            {
                ["threadId"] = turn.ThreadId,
                ["expectedTurnId"] = turn.Id,
                ["clientUserMessageId"] = id,
                ["input"] = Input(new(message.Text, []))
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ExternalAgentException)
        {
            // The turn ended first, or is of a kind that takes no steering.
            if (turn.Steers.TryRemove(id, out _)) turn.Run.TryQueue(message, steer: true);
        }
    }

    // Codex has no call to take a steer back; what it accepted counts as read.
    public Task<bool> WithdrawSteerAsync(ExternalAgentRun run, InjectedMessageDelta message, CancellationToken ct) => Task.FromResult(run.TryUnqueue(message));

    public async Task<bool> ApplyModeAsync(ExternalAgentRun run, ToolPermissionMode mode, CancellationToken ct)
    {
        // Full access answers the turn's own requests from here on. The reviewer can be
        // changed right away; the sandbox cannot, so a turn started without one keeps
        // running without asking until it ends.
        if (mode != ToolPermissionMode.FullAccess && TurnOf(run) is { Id: not null } turn && _server is { } server)
            await server.CallAsync("turn/settings/update", new()
            {
                ["threadId"] = turn.ThreadId, ["turnId"] = turn.Id, ["approvalsReviewer"] = Reviewer(mode)
            }, ct).ConfigureAwait(false);
        run.Mode = mode;
        return mode == ToolPermissionMode.FullAccess || run.Options.ApprovalMode != ToolPermissionMode.FullAccess;
    }

    // ---- events ------------------------------------------------------------------------

    private void OnNotification(string method, JsonElement p)
    {
        if (method == "thread/started" && p.Obj("thread") is { } thread
            && thread.Str("id") is { } childId && thread.Str("parentThreadId") is { } parentId)
            _parents[childId] = parentId;

        if (p.Str("threadId") is not { } threadId || !_turns.TryGetValue(threadId, out var turn)) return;
        var run = turn.Run;
        switch (method)
        {
            case "item/agentMessage/delta":
                var messageId = p.Str("itemId")!;
                if (turn.Items.TryGetValue(messageId, out var message) && message.Array("questions") is { } qs && qs.GetArrayLength() > 0)
                    break;
                var text = turn.PendingEcho + p.Str("delta");
                // Some models repeat the question verbatim as their final answer.
                if (!turn.Streamed.Contains(messageId) && turn.Questions.Any(q => q.Question.StartsWith(text, StringComparison.Ordinal)))
                {
                    turn.PendingEcho = text;
                    break;
                }
                turn.PendingEcho = "";
                turn.Streamed.Add(messageId);
                run.Text(text);
                break;
            case "item/plan/delta":
                turn.Streamed.Add(p.Str("itemId")!);
                run.Text(p.Str("delta"));
                break;
            case "item/reasoning/summaryTextDelta" or "item/reasoning/textDelta":
                // Not told by summaryPartAdded: with OpenAI's own models Codex leaves it out
                // for the first part of each item.
                var passage = (p.Str("itemId"), p.Long("summaryIndex") ?? p.Long("contentIndex"));
                if (turn.Passage != passage) run.BreakThinking();
                turn.Passage = passage;
                run.Thinking(p.Str("delta"));
                break;
            case "item/started" when p.Obj("item") is { } item:
                OnItemStarted(turn, item);
                break;
            case "item/completed" when p.Obj("item") is { } item:
                OnItemCompleted(turn, item);
                break;
            case "item/fileChange/patchUpdated" when p.Str("itemId") is { } itemId:
                turn.Items[itemId] = p;
                run.Tool(new(itemId, AgentTools.Edit, "running", ArgumentsJson: AgentFileChange.ToArguments(CodexItems.Changes(p), run.Options.WorkingDirectory)));
                break;
            case "item/commandExecution/outputDelta" when p.Str("itemId") is { } itemId:
                OnOutput(turn, itemId, p.Str("delta"));
                break;
            case "item/autoApprovalReview/started" when p.Str("targetItemId") is { } target:
                ShowReview(turn, target, ToolActivity.Reviewing);
                break;
            case "item/autoApprovalReview/completed" when p.Str("targetItemId") is { } target:
                if (p.Obj("review") is { } review && review.Str("status") == "approved")
                    ShowReview(turn, target, ToolActivity.AutoApproved(review.Str("rationale") ?? "风险较低"));
                break;
            case "turn/plan/updated" when p.Array("plan") is { } plan:
                run.Tool(new($"todo-{turn.Id}", AgentTools.Todo, "completed", Detail: CodexItems.TodoText(plan)));
                break;
            case "thread/tokenUsage/updated" when p.Obj("tokenUsage") is { } usage:
                OnUsage(turn, usage);
                break;
            case "error" when p.True("willRetry"):
                run.Emit(new ChatChunk(Pending: new("正在重试", p.Obj("error")?.Str("message"))));
                break;
            case "turn/completed" when p.Obj("turn") is { } finished && (turn.Id is null || finished.Str("id") == turn.Id):
                turn.Finished.TrySetResult(finished);
                break;
        }
    }

    private static void OnItemStarted(Turn turn, JsonElement item)
    {
        var run = turn.Run;
        var id = item.Str("id") ?? string.Empty;
        turn.Items[id] = item;
        switch (item.Str("type"))
        {
            case "agentMessage" or "plan" when turn.MessageId != id:
                turn.MessageId = id;
                run.BreakText();
                break;
            case "userMessage" when item.Str("clientId") is { } steer && turn.Steers.TryRemove(steer, out var text):
                run.Injected(text);
                break;
            case "contextCompaction":
                run.Emit(new ChatChunk(Compaction: new(false)));
                break;
            default:
                if (CodexItems.ToTool(item, run.Options.WorkingDirectory) is { } tool) run.Tool(tool);
                break;
        }
    }

    private void OnItemCompleted(Turn turn, JsonElement item)
    {
        var run = turn.Run;
        var id = item.Str("id") ?? string.Empty;
        turn.Items[id] = item;
        turn.Output.Remove(id);
        switch (item.Str("type"))
        {
            case "agentMessage":
                var body = item.Str("text") ?? turn.PendingEcho;
                turn.PendingEcho = "";
                if (item.Array("questions") is { } questions && questions.GetArrayLength() > 0)
                {
                    var start = turn.Questions.Count;
                    foreach (var q in questions.EnumerateArray())
                    {
                        var title = q.Str("title");
                        if (string.IsNullOrWhiteSpace(title)) continue;
                        var options = q.Array("options")?.EnumerateArray()
                            .Select((o, i) => new UserQuestionOption($"o{i + 1}", o.GetString()!)).ToArray() ?? [];
                        turn.Questions.Add(new($"q{turn.Questions.Count + 1}", title, null, options));
                    }
                    if (turn.Questions.Count > start)
                    {
                        turn.Replies.Add(AskImmediatelyAsync(turn, id, turn.Questions.GetRange(start, turn.Questions.Count - start)));
                        break;
                    }
                }
                if (!turn.Streamed.Contains(id) && !turn.Questions.Any(q => q.Question == body.Trim())) run.Text(body);
                break;
            case "plan":
                if (!turn.Streamed.Contains(id)) run.Text(item.Str("text"));
                turn.Plan = item.Str("text");
                break;
            case "contextCompaction":
                run.Emit(new ChatChunk(Compaction: new(true)));
                break;
            case "subAgentActivity" when item.Str("agentThreadId") is { } child && child != turn.ThreadId:
                _parents[child] = turn.ThreadId;
                var update = ChildInfo(child, item.Str("agentPath"), item.Str("model"));
                if (item.Str("agentPath") is not null) turn.ChildLabels[child] = update["label"]!.GetValue<string>();
                var kind = item.Str("kind");
                var ended = kind is "completed" or "interrupted";
                update["status"] = kind switch { "completed" => "completed", "interrupted" => "stopped", _ => "running" };
                update[ended ? "ended_at" : "started_at"] = item.Long("completedAtMs") ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (!ended) update["ended_at"] = null;
                // Newer app-servers send only activity items for spawn. The start and
                // finish have different item ids, so anchor both to the same tool.
                if (!turn.ChildTools.TryGetValue(child, out var toolId))
                    turn.ChildTools[child] = toolId = "codex-child:" + child;
                update["tool_id"] = toolId;
                if (ended) turn.RunningChildren.TryRemove(child, out _);
                else turn.RunningChildren[child] = toolId;
                run.Emit(new ChatChunk(Tool: new ToolCallDelta(toolId, AgentTools.Task,
                    kind switch { "completed" => "completed", "interrupted" => "cancelled", _ => "running" }),
                    Subagents: new JsonObject
                {
                    ["batch"] = "codex:" + turn.ThreadId, ["agents"] = new JsonArray(update)
                }));
                break;
            case "collabAgentToolCall":
                if (item.Array("receiverThreadIds") is { } children)
                    foreach (var receiver in children.EnumerateArray())
                    {
                        if (receiver.GetString() is not { } childId) continue;
                        _parents[childId] = turn.ThreadId;
                        if (item.Str("tool") == "spawnAgent") turn.ChildTools.TryAdd(childId, id);
                    }
                goto default;
            default:
                if (CodexItems.ToTool(item, run.Options.WorkingDirectory) is { } tool) run.Tool(tool);
                break;
        }
    }

    private static string FormatReplies(JsonArray replies) =>
        $"<send_user_message_question_reply>\n{replies.ToJsonString(AgentTools.Json)}\n</send_user_message_question_reply>";

    private async Task<JsonArray> AskImmediatelyAsync(Turn turn, string itemId, List<UserQuestion> questions)
    {
        var replies = new JsonArray();
        foreach (var group in questions.Chunk(4))
        {
            var result = await turn.Run.AskAsync($"{itemId}-{group[0].Id}", group, turn.QuestionToken).ConfigureAwait(false);
            foreach (var answer in result.Answers)
            {
                var index = questions.FindIndex(q => q.Id == answer.Id);
                replies.Add(new JsonObject
                {
                    ["questionItemId"] = new JsonArray("request_user_input_async", itemId, index).ToJsonString(AgentTools.Json),
                    ["question"] = questions[index].Question,
                    ["answer"] = string.Join(", ", ExternalAgentRun.AnswerText(answer))
                });
            }
        }
        // A live answer is input to the current turn, not a second visible user
        // message. In plan mode keep the answers with the pending plan decision.
        if (!turn.Run.PlanMode && !turn.Finished.Task.IsCompleted && turn.Id is { } turnId && _server is { } server)
        {
            try
            {
                await server.CallAsync("turn/steer", new()
                {
                    ["threadId"] = turn.ThreadId, ["expectedTurnId"] = turnId,
                    ["clientUserMessageId"] = AnswerPrefix + itemId,
                    ["input"] = Input(new(FormatReplies(replies), []))
                }, turn.QuestionToken).ConfigureAwait(false);
                return [];
            }
            catch (ExternalAgentException) when (server.IsRunning)
            {
                // The turn ended before Codex accepted the input, or cannot be steered.
            }
        }
        return replies;
    }

    private static void ShowReview(Turn turn, string itemId, string activity)
    {
        if (turn.Items.TryGetValue(itemId, out var item) && CodexItems.ToTool(item, turn.Run.Options.WorkingDirectory) is { } tool)
            turn.Run.Tool(tool with { Status = "running", Activity = activity });
    }

    private static void OnOutput(Turn turn, string itemId, string? delta)
    {
        if (!turn.Output.TryGetValue(itemId, out var output)) output = (new StringBuilder(), DateTime.MinValue);
        output.Text.Append(delta);
        if (DateTime.UtcNow - output.Shown >= OutputInterval && turn.Items.TryGetValue(itemId, out var item)
            && CodexItems.ToTool(item, turn.Run.Options.WorkingDirectory) is { } tool)
        {
            turn.Run.Tool(tool with { ResultPreviewJson = AgentTools.Result(true, output.Text.ToString()) });
            output.Shown = DateTime.UtcNow;
        }
        turn.Output[itemId] = output;
    }

    private static void OnUsage(Turn turn, JsonElement usage)
    {
        if (usage.Obj("last") is not { } last) return;
        turn.PromptTokens += (int)(last.Long("inputTokens") ?? 0);
        turn.CompletionTokens += (int)(last.Long("outputTokens") ?? 0);
        turn.CachedTokens += (int)(last.Long("cachedInputTokens") ?? 0);
        turn.Run.Emit(new ChatChunk(ContextUsage: new((int?)last.Long("totalTokens"), (int)(usage.Long("modelContextWindow") ?? 0))));
    }

    // ---- requests ------------------------------------------------------------------------

    private async Task<JsonNode> OnRequestAsync(string method, JsonElement p, CancellationToken resolved)
    {
        var threadId = p.Str("threadId") ?? string.Empty;
        var sourceThread = threadId;
        // A subagent asks on its own thread; the conversation is its parent's.
        while (!_turns.ContainsKey(threadId) && _parents.TryGetValue(threadId, out var parent)) threadId = parent;
        if (!_turns.TryGetValue(threadId, out var turn) || turn.Run.Stopping)
            throw new ExternalAgentException("No turn is running for this thread.");
        var run = turn.Run;
        var requestId = Guid.NewGuid().ToString("N");
        string? Reason(string? reason) => sourceThread == threadId ? reason
            : string.IsNullOrWhiteSpace(reason) ? "来自 Codex 子代理" : $"来自 Codex 子代理 · {reason}";
        switch (method)
        {
            case "item/commandExecution/requestApproval":
            {
                var host = p.Obj("networkApprovalContext")?.Str("host");
                var command = CodexItems.Command(p);
                var offered = p.Array("availableDecisions");
                bool Supports(string decision) => offered is null || offered.Value.EnumerateArray()
                    .Any(d => d.ValueKind == JsonValueKind.String && d.GetString() == decision);
                if (!Supports("accept")) return new JsonObject { ["decision"] = "cancel" };
                var answer = await run.ApproveAsync(new(requestId, run.ConversationId, AgentApprovalKind.Command, run.AgentName,
                    Command: command, WorkingDirectory: p.Str("cwd"),
                    Reason: Reason(host is null ? p.Str("reason") : $"访问网络 {host}"),
                    SessionGrant: Supports("acceptForSession") ? host ?? "此命令" : null), resolved).ConfigureAwait(false);
                if (answer.Decision == AgentApprovalDecision.Deny && !Supports("decline") && !string.IsNullOrWhiteSpace(answer.Note))
                {
                    run.TryQueue(new(answer.Note.Trim()));
                    return new JsonObject { ["decision"] = "cancel" };
                }
                return Decision(turn, answer);
            }
            case "item/fileChange/requestApproval":
            {
                var changes = p.Str("itemId") is { } itemId && turn.Items.TryGetValue(itemId, out var item) ? CodexItems.Changes(item) : [];
                var answer = await run.ApproveAsync(new(requestId, run.ConversationId, AgentApprovalKind.FileChange, run.AgentName,
                    WorkingDirectory: turn.Run.Options.WorkingDirectory, Changes: changes, Reason: Reason(p.Str("reason")), SessionGrant: "修改这些文件"), resolved).ConfigureAwait(false);
                return Decision(turn, answer);
            }
            case "item/permissions/requestApproval":
            {
                var permissions = p.Obj("permissions") is { } asked ? JsonNode.Parse(asked.GetRawText())! : new JsonObject();
                var answer = await run.ApproveAsync(new(requestId, run.ConversationId, AgentApprovalKind.Tool, run.AgentName,
                    ToolName: "额外权限", ArgumentsJson: permissions.ToJsonString(AgentTools.Json), Reason: Reason(p.Str("reason")),
                    SessionGrant: "这些权限"), resolved).ConfigureAwait(false);
                var allowed = answer.Decision is AgentApprovalDecision.AllowOnce or AgentApprovalDecision.AllowSession;
                if (!allowed) AfterDenial(turn, answer);
                return new JsonObject
                {
                    ["permissions"] = allowed ? permissions : new JsonObject(),
                    ["scope"] = answer.Decision == AgentApprovalDecision.AllowSession ? "session" : "turn"
                };
            }
            case "item/tool/requestUserInput":
                return await AnswerQuestionsAsync(run, p, resolved).ConfigureAwait(false);
            case "mcpServer/elicitation/request":
                return await AnswerElicitationAsync(turn, p, requestId, resolved).ConfigureAwait(false);
            default:
                throw new NotSupportedException($"{method} is not supported.");
        }
    }

    /// <summary>A refusal with a note lets the turn go on and tells the agent what to do
    /// instead; one without stops it.</summary>
    private JsonObject Decision(Turn turn, AgentApprovalAnswer answer)
    {
        if (answer.Decision == AgentApprovalDecision.Deny && !string.IsNullOrWhiteSpace(answer.Note)) AfterDenial(turn, answer);
        return new JsonObject
        {
            ["decision"] = answer.Decision switch
            {
                AgentApprovalDecision.AllowOnce => "accept",
                AgentApprovalDecision.AllowSession => "acceptForSession",
                _ => string.IsNullOrWhiteSpace(answer.Note) ? "cancel" : "decline"
            }
        };
    }

    private void AfterDenial(Turn turn, AgentApprovalAnswer answer)
    {
        if (!string.IsNullOrWhiteSpace(answer.Note)) Steer(turn.Run, new(answer.Note.Trim()));
        else if (_server is { } server)
            _ = server.CallAsync("turn/interrupt", new() { ["threadId"] = turn.ThreadId, ["turnId"] = turn.Id }, CancellationToken.None);
    }

    private static async Task<JsonNode> AnswerQuestionsAsync(ExternalAgentRun run, JsonElement p, CancellationToken ct)
    {
        var questions = p.Array("questions")?.EnumerateArray().Select(q => new UserQuestion(
            q.Str("id")!, q.Str("question") ?? string.Empty, q.Str("header"),
            q.Array("options")?.EnumerateArray()
                .Select((o, i) => new UserQuestionOption($"o{i + 1}", o.Str("label") ?? string.Empty, o.Str("description")))
                .ToArray() ?? [])).ToArray() ?? [];
        var result = await run.AskAsync(p.Str("itemId") ?? Guid.NewGuid().ToString("N"), questions, ct).ConfigureAwait(false);
        var answers = new JsonObject();
        foreach (var answer in result.Answers)
            answers[answer.Id] = new JsonObject
            {
                ["answers"] = new JsonArray(ExternalAgentRun.AnswerText(answer).Select(t => (JsonNode)t).ToArray())
            };
        return new JsonObject { ["answers"] = answers };
    }

    /// <summary>MCP servers confirm a tool call this way. One that wants a form filled in
    /// or a page opened is declined: there is nowhere to do either here.</summary>
    private async Task<JsonNode> AnswerElicitationAsync(Turn turn, JsonElement p, string requestId, CancellationToken ct)
    {
        var run = turn.Run;
        var form = p.Obj("requestedSchema")?.Obj("properties") is { } fields && fields.EnumerateObject().Any();
        if (p.Str("mode") == "url" || form) return new JsonObject { ["action"] = "decline" };
        var answer = await run.ApproveAsync(new(requestId, run.ConversationId, AgentApprovalKind.Tool, run.AgentName,
            ToolName: p.Str("serverName"), Reason: p.Str("message")), ct).ConfigureAwait(false);
        if (answer.Decision == AgentApprovalDecision.AllowOnce)
            return new JsonObject { ["action"] = "accept", ["content"] = new JsonObject() };
        AfterDenial(turn, answer);
        return new JsonObject { ["action"] = "decline" };
    }

    // ---- sessions on disk ------------------------------------------------------------------

    // A separate Codex terminal is invisible to this app-server's thread status.
    // Probe the writer's existing handle; a stale file alone is not ownership.
    private static bool HasWriter(string id)
    {
        var path = Path.Combine(CodexHome, "thread-writer-locks", id + ".lock");
        if (!File.Exists(path)) return false;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (IOException) { return true; }
    }

    private static JsonObject ChildInfo(string id, string? path, string? model)
    {
        var agent = new JsonObject { ["id"] = id, ["label"] = path?.Split('/').LastOrDefault() ?? "Codex" };
        if (!string.IsNullOrEmpty(model)) agent["model"] = model;
        return agent;
    }

    // A fork inherits its ancestor's activity items. Only list the children of this thread.
    public async Task<IReadOnlyList<JsonObject>> ListChildrenAsync(string parentId, CancellationToken ct)
    {
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        var children = new List<JsonObject>();
        string? cursor = null;
        do
        {
            var page = await lease.Server.CallAsync("thread/list", new()
            {
                ["parentThreadId"] = parentId, ["sourceKinds"] = new JsonArray("subAgentThreadSpawn"),
                ["sortKey"] = "updated_at", ["cursor"] = cursor, ["limit"] = 50
            }, ct).ConfigureAwait(false);
            if (page.Array("data") is { } data)
                foreach (var thread in data.EnumerateArray())
                {
                    if (thread.Str("parentThreadId") != parentId || thread.Str("id") is not { } id) continue;
                    var path = thread.Obj("source")?.Obj("subAgent")?.Obj("thread_spawn")?.Str("agent_path");
                    var agent = ChildInfo(id, path ?? thread.Str("agentNickname"), thread.Str("model"));
                    agent["status"] = thread.Obj("status")?.Str("type") == "active" ? "running" : "history";
                    children.Add(agent);
                }
            cursor = page.Str("nextCursor");
        } while (cursor is not null);
        return children;
    }

    public async Task<(IReadOnlyList<ExternalAgentHistoryMessage> Messages, string? Status)> ReadChildAsync(
        string parentId, string id, CancellationToken ct)
    {
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        var read = await lease.Server.CallAsync("thread/read", new() { ["threadId"] = id, ["includeTurns"] = true }, ct).ConfigureAwait(false);
        if (read.Obj("thread") is not { } thread || thread.Str("parentThreadId") != parentId)
            throw new ExternalAgentException("找不到此对话的子代理。");
        var status = thread.Array("turns") is { } turns && turns.GetArrayLength() > 0
            ? turns[turns.GetArrayLength() - 1].Str("status") : null;
        return (CodexHistory.Read(thread, thread.Str("cwd")), status);
    }

    public async Task<IReadOnlyList<ExternalAgentProject>> ListProjectsAsync(CancellationToken ct)
    {
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        var projects = new List<ExternalAgentProject>();
        string? cursor = null;
        do
        {
            var page = await lease.Server.CallAsync("project/list", new() { ["cursor"] = cursor }, ct).ConfigureAwait(false);
            if (page.Array("data") is { } data)
                foreach (var project in data.EnumerateArray())
                    if (project.Array("roots") is { } roots && roots.GetArrayLength() > 0
                        && roots[0].Str("path") is { Length: > 0 } path && project.Str("name") is { } name)
                        projects.Add(new(name, path, ExternalAgents.CodexProviderId));
            cursor = page.Str("nextCursor");
        } while (cursor is not null);
        return projects;
    }

    public async IAsyncEnumerable<ExternalAgentSession> ListSessionsAsync(
        string folder, [EnumeratorCancellation] CancellationToken ct)
    {
        if (ExternalAgentLocator.Find(ExternalAgentKind.Codex) is null) yield break;
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        var oldest = ExternalAgentProvider.OldestSession;
        string? cursor = null;
        do
        {
            var page = await lease.Server.CallAsync("thread/list", new()
            {
                ["cwd"] = folder,
                ["cursor"] = cursor,
                ["limit"] = 50,
                ["sortKey"] = "updated_at",
                ["sourceKinds"] = new JsonArray("cli", "vscode")
            }, ct).ConfigureAwait(false);
            if (page.Array("data") is { } data)
                foreach (var thread in data.EnumerateArray())
                {
                    if (thread.Long("updatedAt") is not { } seconds) continue;
                    var updated = DateTimeOffset.FromUnixTimeSeconds(seconds);
                    if (updated < oldest) yield break;
                    if (thread.Str("originator") == CodexAppServer.ClientName || thread.Str("id") is not { } id
                        || string.IsNullOrWhiteSpace(thread.Str("preview"))
                        || thread.Obj("status")?.Str("type") == "active" || HasWriter(id)) continue;
                    yield return new(ExternalAgentKind.Codex, id,
                        ClaudeSessionFiles.OneLine(thread.Str("name") ?? thread.Str("preview")!), updated);
                }
            cursor = page.Str("nextCursor");
        } while (cursor is not null);
    }

    // A queued input, plan or terminal edit can change turn boundaries. Never guess
    // a fork point by the number of local assistant bubbles alone.
    public async Task<string> ForkAsync(string sessionId, IReadOnlyList<string> prompts, bool retry, CancellationToken ct)
    {
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        var server = lease.Server;
        var read = await server.CallAsync("thread/read", new() { ["threadId"] = sessionId, ["includeTurns"] = true }, ct).ConfigureAwait(false);
        var thread = read.Obj("thread") ?? throw new ExternalAgentException("找不到 Codex 会话。");
        if (_turns.ContainsKey(sessionId) || thread.Obj("status")?.Str("type") == "active")
            throw new ExternalAgentException("Codex 上一轮尚未结束，请稍后重试。");

        var matched = 0;
        string? boundary = null;
        var afterPlan = false;
        foreach (var turn in thread.Array("turns")?.EnumerateArray() ?? default)
        {
            var before = matched;
            var continuation = false;
            foreach (var item in turn.Array("items")?.EnumerateArray() ?? default)
            {
                if (item.Str("type") != "userMessage") continue;
                var text = string.Join("\n", item.Array("content")?.EnumerateArray().Select(x => x.Str("text")).OfType<string>() ?? []);
                var clientId = item.Str("clientId");
                var expected = matched < prompts.Count ? prompts[matched].Trim() : null;
                // Older versions sent the plan acknowledgement without a client id.
                // An imported terminal history can contain the same text explicitly.
                if (clientId?.StartsWith(PlanPrefix, StringComparison.Ordinal) == true
                    || (text.Trim() != expected && (clientId?.StartsWith(AnswerPrefix, StringComparison.Ordinal) == true
                        || (afterPlan && clientId is null && text == ImplementPlan))))
                {
                    continuation = true;
                    continue;
                }
                if (!retry && boundary is not null) break;
                if (expected is null || (text.Trim() != expected
                    && !text.StartsWith(prompts[matched].TrimEnd() + "\n\nAttached files:", StringComparison.Ordinal)
                    && !(text.StartsWith("<send_user_message_question_reply>", StringComparison.Ordinal)
                        && text.EndsWith("</send_user_message_question_reply>\n\n" + expected, StringComparison.Ordinal))))
                    throw new ExternalAgentException("Codex 历史与当前对话不一致，无法定位分支。");
                matched++;
            }
            if (!retry && boundary is not null && !continuation) break;
            afterPlan = turn.Array("items")?.EnumerateArray().Any(i => i.Str("type") == "plan") == true;
            if (matched == prompts.Count && (matched > before || (!retry && continuation)))
            {
                if (retry && matched - before > 1)
                    throw new ExternalAgentException("该轮包含插队消息，无法只重试其中一条。");
                boundary = turn.Str("id");
            }
        }
        // Stopped before turn/start was accepted: there is nothing to rewind.
        if (retry && matched == prompts.Count - 1) return sessionId;
        if (boundary is null) throw new ExternalAgentException("找不到对应的 Codex 轮次。");
        var result = await server.CallAsync("thread/fork", new()
        {
            ["threadId"] = sessionId,
            [retry ? "beforeTurnId" : "lastTurnId"] = boundary
        }, ct).ConfigureAwait(false);
        var fork = result.Obj("thread")?.Str("id") ?? throw new ExternalAgentException("Codex 未返回分支会话。");
        // Resume with this conversation's sandbox and shell settings on the next turn.
        await server.CallAsync("thread/unsubscribe", new() { ["threadId"] = fork }, ct).ConfigureAwait(false);
        return fork;
    }

    public async Task<IReadOnlyList<ExternalAgentHistoryMessage>> ReadSessionAsync(string folder, string sessionId, CancellationToken ct)
    {
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        var read = await lease.Server.CallAsync("thread/read", new() { ["threadId"] = sessionId, ["includeTurns"] = true }, ct).ConfigureAwait(false);
        var thread = read.Obj("thread") ?? throw new ExternalAgentException("找不到 Codex 会话。");
        if (thread.Obj("status")?.Str("type") == "active" || HasWriter(sessionId))
            throw new ExternalAgentException("该会话正在使用中，请先关闭原会话。");
        return CodexHistory.Read(thread, folder);
    }
}
