using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>
/// Claude Code in its streaming mode: one process per conversation, kept between turns
/// and picked up again from its session file after it has been let go.
/// </summary>
internal sealed partial class ClaudeEngine : IExternalAgentEngine
{
    public void AttachReplies(Action<ExternalAgentRun, Func<CancellationToken, Task>> start) => ReplyStarted = start;
    public Task<IReadOnlyList<JsonObject>> ListChildrenAsync(string parentId, string folder, CancellationToken ct) =>
        Task.Run(() => ClaudeSessionFiles.ListChildren(folder, parentId, ct), ct);
    public Task<(IReadOnlyList<ExternalAgentHistoryMessage> Messages, string? Status)> ReadChildAsync(
        string parentId, string folder, string id, CancellationToken ct) =>
        Task.Run(() => ClaudeSessionFiles.ReadChild(folder, parentId, id, ct), ct);
    public Task<IReadOnlyList<ExternalAgentProject>> ListProjectsAsync(CancellationToken ct) =>
        Task.Run(ClaudeSessionFiles.ListProjects, ct);
    public Task<(string? SessionId, ClaudeFork? PendingFork)> ForkAsync(string folder, string sessionId,
        ClaudeFork? pending, IReadOnlyList<string> prompts, bool retry, CancellationToken ct, string? messageId = null) =>
        Task.Run(() => ClaudeSessionFiles.Fork(folder, sessionId, pending, prompts, retry, ct), ct);

    private volatile bool _background;
    private TimeSpan IdleLimit => _background ? TimeSpan.FromSeconds(3) : TimeSpan.FromMinutes(3);

    public void SetBackgroundMode(bool background)
    {
        _background = background;
        if (!background) return;
        foreach (var session in _sessions.Values)
            lock (session.Gate)
                if (!session.Opening && session.Turn is null && session.Background.Length == 0)
                    session.Idle?.Change(IdleLimit, Timeout.InfiniteTimeSpan);
    }
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReconnectLimit = TimeSpan.FromSeconds(5);

    internal Action<ExternalAgentRun, Func<CancellationToken, Task>>? ReplyStarted { get; set; }

    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    // ---- probing -------------------------------------------------------------------------

    public async Task<(ExternalAgentStatus Status, IReadOnlyList<ProviderModel> Models)> ProbeAsync(CancellationToken ct)
    {
        if (ExternalAgentLocator.Find(ExternalAgentKind.ClaudeCode) is not { } path)
            return (new(ExternalAgentAvailability.NotInstalled), []);
        // "2.1.358 (Claude Code)"
        var version = (await ExternalAgentLocator.RunAsync(path, ct, "--version").ConfigureAwait(false)).Output.Split(' ')[0].Trim();
        var (_, auth) = await ExternalAgentLocator.RunAsync(path, ct, "auth", "status").ConfigureAwait(false);
        if (!auth.Contains("\"loggedIn\": true", StringComparison.Ordinal))
            return (new(ExternalAgentAvailability.SignedOut, version, path), []);

        await using var process = ClaudeProcess.Start(path, null, ["--no-session-persistence"], _ => { },
            (_, _) => throw new NotSupportedException());
        var hello = await AskAsync(new() { ["subtype"] = "initialize" }).ConfigureAwait(false);
        var own = (await AppliedAsync().ConfigureAwait(false)).Str("model");

        var listed = hello.Array("models")?.EnumerateArray().Where(m => m.Str("value") is not null).ToArray() ?? [];
        var models = new List<ProviderModel>();
        string? ownId = null;
        foreach (var model in listed)
        {
            var id = model.Str("value")!;
            var name = model.Str("displayName");
            var resolved = model.Str("resolvedModel");
            if (id == "default")
            {
                // Listed for the model behind it, unless that has an entry of its own.
                if (resolved is null || listed.Any(m => m.Str("value") != id && m.Str("resolvedModel") == resolved)) continue;
                (id, name) = (resolved, null);
            }
            // The effort a model starts with depends on the model, and only Claude Code knows it.
            await AskAsync(new() { ["subtype"] = "set_model", ["model"] = id }).ConfigureAwait(false);
            models.Add(ToModel(id, NameOf(id, resolved, name), model, (await AppliedAsync().ConfigureAwait(false)).Str("effort")));
            // The entry for the user's own setting comes last, after others for the same model.
            if (resolved == own) ownId = id;
        }
        return (new(ExternalAgentAvailability.Ready, version, path), ExternalAgentProvider.StartingWith(ownId ?? own, models));

        Task<JsonElement> AskAsync(JsonObject request) => process.ControlAsync(request, ct).WaitAsync(TimeSpan.FromSeconds(30), ct);

        // What a turn would run with, from every place Claude Code takes its settings.
        async Task<JsonElement> AppliedAsync() =>
            (await AskAsync(new() { ["subtype"] = "get_settings" }).ConfigureAwait(false)).Obj("applied") ?? default;
    }

    private static ProviderModel ToModel(string id, string name, JsonElement model, string? effort)
    {
        var efforts = model.Array("supportedEffortLevels")?.EnumerateArray().Select(e => e.GetString()).OfType<string>().ToArray() ?? [];
        return new ProviderModel(id, name,
            SupportsVision: true, SupportsReasoningEffort: efforts.Length > 0,
            Description: model.Str("description"),
            ThinkingConfig: ExternalAgentProvider.Efforts(ThinkingParamKind.AnthropicAdaptive, efforts, effort));
    }

    /// <summary>With the version, which Claude Code leaves out of the entries that follow
    /// the latest model: "Opus" with claude-opus-5-6 behind it is "Opus 5.6".</summary>
    internal static string NameOf(string id, string? resolved, string? listed)
    {
        if (id is "haiku" or "sonnet" or "opus" or "fable" && !string.IsNullOrWhiteSpace(resolved)
            && !resolved.StartsWith("claude-" + id + "-", StringComparison.OrdinalIgnoreCase))
            return $"{char.ToUpperInvariant(id[0])}{id[1..]} · {resolved}";
        if (VersionedModel().Match(resolved ?? "") is not { Success: true } match) return listed ?? id;
        var family = match.Groups[1].Value;
        var name = $"{char.ToUpperInvariant(family[0])}{family[1..]} {match.Groups[2].Value}"
            + (match.Groups[3].Success ? $".{match.Groups[3].Value}" : "")
            + (match.Groups[4].Success ? " 1M" : "");
        return listed is null || name.StartsWith(listed, StringComparison.Ordinal) ? name : listed;
    }

    [GeneratedRegex(@"^claude-([a-z]+)-(\d+)(?:-(\d{1,2}))?(?:-\d{8})?(\[1m\])?$")]
    private static partial Regex VersionedModel();

    // ---- sessions --------------------------------------------------------------------------

    private sealed class Session(string conversationId) : IAsyncDisposable
    {
        public string ConversationId => conversationId;
        public ClaudeProcess? Process;
        public string? SessionId;
        public string? WorkingDirectory;
        public string? Attachments;
        public string? Effort;
        public string? ModelId;
        public readonly Lock Gate = new();
        public volatile Turn? Turn;
        public Timer? Idle;
        public bool Opening;
        /// <summary>Whether this version reports what became of each message handed over.
        /// Without that a mid-run message is kept back and sent as the next one.</summary>
        public bool ReportsDelivery;
        public volatile string[] Background = [];
        public ExternalAgentRun? NextReply;
        public readonly Dictionary<string, TaskCompletionSource<string>> Unconfirmed = [];
        public bool McpConfigured;
        public IReadOnlyList<string> McpTools = [];

        public async ValueTask DisposeAsync()
        {
            if (Idle is { } idle) await idle.DisposeAsync().ConfigureAwait(false);
            if (Process is { } process) await process.DisposeAsync().ConfigureAwait(false);
            Process = null;
        }
    }

    private sealed class Turn(ExternalAgentRun run)
    {
        public ExternalAgentRun Run => run;
        /// <summary>Messages handed over and not yet read, by uuid.</summary>
        public readonly ConcurrentDictionary<string, string> Queued = new(StringComparer.Ordinal);
        /// <summary>The message that opened the turn; it is on screen already.</summary>
        public string? OpeningId;
        public readonly ConcurrentDictionary<string, ToolCallDelta> Tools = new(StringComparer.Ordinal);
        public readonly HashSet<string> Streamed = new(StringComparer.Ordinal);
        public readonly HashSet<string> Children = new(StringComparer.Ordinal);
        public string? MessageId;
        public bool Declined;
        public int ContextTokens;
        public readonly Channel<JsonElement> Results = Channel.CreateUnbounded<JsonElement>();
        public volatile bool BetweenReplies;
        public bool AwaitingReply;
        public readonly HashSet<string> Removed = new(StringComparer.Ordinal);
        public readonly HashSet<string> StopConfirmed = new(StringComparer.Ordinal);
    }

    private async Task OpenAsync(Session session, ExternalAgentRun run, CancellationToken ct)
    {
        // Claude Code ignores an added folder that does not exist yet.
        var attachments = run.Options.AttachmentRoot != run.Options.WorkingDirectory && Directory.Exists(run.Options.AttachmentRoot)
            ? run.Options.AttachmentRoot : null;

        // The effort is fixed when the process starts, and so are the folders.
        if (session.Process is { } old && (!old.IsRunning || session.Effort != run.Effort || session.Attachments != attachments
            || session.WorkingDirectory != run.Options.WorkingDirectory || session.SessionId != run.Options.SessionId
            || !session.McpTools.SequenceEqual(run.Options.Mcp?.Tools ?? [])))
        {
            await old.DisposeAsync().ConfigureAwait(false);
            lock (session.Gate) session.Unconfirmed.Clear();
            session.Process = null;
        }

        if (session.Process is null)
        {
            var path = ExternalAgentLocator.Find(ExternalAgentKind.ClaudeCode) ?? throw new ExternalAgentException("未安装 Claude Code。");
            if (run.Options.SessionId is { } resumeId)
                ClaudeSessionFiles.CheckAvailable(ClaudeSessionFiles.ConfigFolder, resumeId);
            var fork = run.Options.PendingFork;
            if (fork is not null && File.Exists(ClaudeSessionFiles.Transcript(run.Options.WorkingDirectory, run.Options.SessionId!)))
                fork = null;
            var isNew = run.Options.SessionId is null;
            session.SessionId = run.Options.SessionId ?? Guid.NewGuid().ToString();
            session.WorkingDirectory = run.Options.WorkingDirectory;
            session.Attachments = attachments;
            session.Effort = run.Effort;
            session.ModelId = run.ModelId;
            List<string> arguments =
            [
                isNew || fork is not null ? "--session-id" : "--resume", session.SessionId,
                "--permission-mode", PermissionMode(run.Mode, run.PlanMode),
                // Allows switching to full access later; does not switch it on.
                "--allow-dangerously-skip-permissions"
            ];
            session.McpTools = run.Options.Mcp?.Tools ?? [];
            if (session.McpTools.Count > 0) arguments.AddRange(["--allowedTools", "mcp__molagpt"]);
            if (fork is not null)
            {
                var source = ClaudeSessionFiles.Transcript(fork.SourceDirectory, fork.SessionId);
                if (!File.Exists(source)) throw new ExternalAgentException("找不到分支所需的 Claude Code 原会话。");
                arguments.AddRange(["--resume", source, "--fork-session", "--resume-session-at", fork.MessageId]);
            }
            if (run.ModelId != ExternalAgents.DefaultModelId) arguments.AddRange(["--model", run.ModelId]);
            if (run.Effort is not null) arguments.AddRange(["--effort", run.Effort]);
            // Otherwise reading an attachment would need approval: it lies outside the project.
            if (attachments is not null) arguments.AddRange(["--add-dir", attachments]);
            session.Process = ClaudeProcess.Start(path, run.Options.WorkingDirectory, arguments,
                message => OnMessage(session, message), (request, withdrawn) => OnPermissionAsync(session, request, withdrawn));
            session.Background = [];
            session.NextReply = null;
            session.McpConfigured = false;
            if (isNew) run.State(new(SessionId: session.SessionId));
            return;
        }

        if (session.ModelId != run.ModelId)
        {
            await session.Process.ControlAsync(new() { ["subtype"] = "set_model", ["model"] = run.ModelId }, ct).ConfigureAwait(false);
            session.ModelId = run.ModelId;
        }
        await SetModeAsync(session.Process, PermissionMode(run.Mode, run.PlanMode), ct).ConfigureAwait(false);
    }

    private static string PermissionMode(ToolPermissionMode mode, bool plan) => plan ? "plan" : mode switch
    {
        ToolPermissionMode.AutoReview => "auto",
        ToolPermissionMode.FullAccess => "bypassPermissions",
        _ => "default"
    };

    private static Task SetModeAsync(ClaudeProcess process, string mode, CancellationToken ct) =>
        process.ControlAsync(new() { ["subtype"] = "set_permission_mode", ["mode"] = mode }, ct);

    private async Task RetireAsync(Session session)
    {
        lock (session.Gate)
        {
            if (session.Opening || session.Turn is not null || session.Background.Length > 0) return;
            if (!_sessions.TryRemove(new(session.ConversationId, session))) return;
            session.NextReply = null;
            session.Idle?.Dispose();
            session.Idle = null;
        }
        await session.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _sessions.Values) await session.DisposeAsync().ConfigureAwait(false);
        _sessions.Clear();
    }

    // ---- running a turn --------------------------------------------------------------------

    public async Task RunAsync(ExternalAgentRun run, CancellationToken ct)
    {
        Session session;
        while (true)
        {
            session = _sessions.GetOrAdd(run.ConversationId, id => new Session(id));
            lock (session.Gate)
            {
                if (!_sessions.TryGetValue(run.ConversationId, out var current) || current != session) continue;
                if (session.Opening || session.Turn is not null) throw new ExternalAgentException("上一轮尚未结束。");
                session.Opening = true;
                session.Idle?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                session.NextReply = null;
                break;
            }
        }

        var turn = new Turn(run);
        try
        {
            await OpenAsync(session, run, ct).ConfigureAwait(false);
            lock (session.Gate)
            {
                session.Turn = turn;
                session.Opening = false;
            }
        }
        catch
        {
            lock (session.Gate) session.Opening = false;
            await RetireAsync(session).ConfigureAwait(false);
            throw;
        }
        await DriveAsync(session, turn, false, ct).ConfigureAwait(false);
    }

    private async Task DriveAsync(Session session, Turn turn, bool startedByCli, CancellationToken ct)
    {
        var run = turn.Run;
        var process = session.Process!;
        try
        {
            if (!session.McpConfigured && run.Options.Mcp is { } mcp)
            {
                await process.ControlAsync(new() { ["subtype"] = "initialize" }, ct).ConfigureAwait(false);
                var reply = await process.ControlAsync(new()
                {
                    ["subtype"] = "mcp_set_servers",
                    ["servers"] = new JsonObject
                    {
                        ["molagpt"] = new JsonObject { ["type"] = "http", ["url"] = mcp.Url, ["headers"] = mcp.Headers }
                    }
                }, ct).ConfigureAwait(false);
                if (reply.Obj("errors")?.Str("molagpt") is { } error) throw new ExternalAgentException(error);
                session.McpConfigured = true;
            }

            AgentInput? input = startedByCli ? null : run.Input;
            while (true)
            {
                if (input is not null)
                {
                    turn.OpeningId = Guid.NewGuid().ToString();
                    turn.Queued[turn.OpeningId] = input.Text;
                    await process.SendUserAsync(turn.OpeningId, Content(input)).ConfigureAwait(false);
                }
                await WaitForResultAsync(session, process, turn, ct).ConfigureAwait(false);
                if (run.Options.PendingFork is not null && input == run.Input)
                    run.State(new(SessionId: session.SessionId));
                lock (session.Gate)
                {
                    // The reader may have started another reply since the result was dequeued.
                    if (!CanSettle(session, turn))
                    {
                        input = null;
                        continue;
                    }
                    if (run.NextOrSettle() is not { } queued)
                    {
                        ReleaseTurn(session, turn);
                        return;
                    }
                    turn.BetweenReplies = false;
                    run.Injected(queued);
                    input = new(queued.Text, []);
                }
            }
        }
        finally
        {
            lock (session.Gate)
                if (session.Turn == turn) ReleaseTurn(session, turn);
        }
    }

    private void ReleaseTurn(Session session, Turn turn)
    {
        session.NextReply = turn.Run.Stopping ? null : turn.Run.NextReply(session.SessionId);
        session.Turn = null;
        session.Idle ??= new Timer(_ => _ = RetireAsync(session));
        session.Idle.Change(IdleLimit, Timeout.InfiniteTimeSpan);
    }

    private static bool CanSettle(Session session, Turn turn) =>
        session.Background.Length == 0 && turn.Removed.Count == 0 && !turn.AwaitingReply && turn.BetweenReplies
        && (turn.Queued.IsEmpty || !session.ReportsDelivery) && !turn.Results.Reader.TryPeek(out _);

    /// <summary>Wait until the agent has answered everything it was handed. A message
    /// that came too late for one turn gets a turn, and a result, of its own; so does
    /// work the agent had started by itself before the message arrived.</summary>
    private static async Task WaitForResultAsync(Session session, ClaudeProcess process, Turn turn, CancellationToken ct)
    {
        while (true)
        {
            var next = turn.Results.Reader.ReadAsync().AsTask();
            var over = Task.WhenAny(next, process.Exited);
            try
            {
                await over.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                turn.Run.Stopping = true;
                Task interrupt = process.ControlAsync(new() { ["subtype"] = "interrupt", ["cancel_queued"] = true }, CancellationToken.None);
                await Task.WhenAll(interrupt, over).WaitAsync(StopLimit, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                // It would answer the next message with the rest of this one.
                if (!next.IsCompleted || session.Background.Length > 0)
                    await process.DisposeAsync().ConfigureAwait(false);
                throw;
            }
            if (!next.IsCompleted) throw process.Gone();

            var result = await next.ConfigureAwait(false);
            if (result.ValueKind == JsonValueKind.Undefined) return;
            Report(turn, result);
            if (result.True("is_error") && !turn.Declined) throw Failure(result);
            turn.Declined = false;
            // Keep the stream (and its approval route) alive between CLI turns.
            // A background completion can start a fresh reply without any new user input.
            lock (session.Gate)
                if (CanSettle(session, turn)) return;
        }
    }

    private static void Report(Turn turn, JsonElement result)
    {
        if (result.Obj("usage") is { } usage)
        {
            var cached = (int)(usage.Long("cache_read_input_tokens") ?? 0);
            var prompt = (int)(usage.Long("input_tokens") ?? 0) + (int)(usage.Long("cache_creation_input_tokens") ?? 0) + cached;
            var output = (int)(usage.Long("output_tokens") ?? 0);
            if (prompt > 0) turn.Run.Emit(new ChatChunk(Usage: new Usage(prompt, output, prompt + output, cached)));
        }
        var window = result.Obj("modelUsage") is { } models && models.EnumerateObject().Any()
            ? models.EnumerateObject().Max(m => m.Value.Long("contextWindow") ?? 0)
            : 0;
        if (turn.ContextTokens > 0) turn.Run.Emit(new ChatChunk(ContextUsage: new(turn.ContextTokens, (int)window)));
    }

    private static ExternalAgentException Failure(JsonElement result)
    {
        if (result.Long("api_error_status") == 401) return new("Claude Code 未登录或登录已失效，请在终端运行 claude auth login。");
        var text = result.Str("result") is { Length: > 0 } said ? said
            : result.Array("errors") is { } errors && errors.GetArrayLength() > 0 ? errors[0].ToString()
            : null;
        return new(text?.StartsWith("No conversation found", StringComparison.Ordinal) == true
            ? "无法接续原会话：会话记录不存在。"
            : text ?? "Claude Code 未能完成这一轮。");
    }

    private static JsonArray Content(AgentInput input)
    {
        var content = new JsonArray();
        foreach (var image in input.Images)
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject
                {
                    ["type"] = "base64",
                    ["media_type"] = image.MimeType,
                    ["data"] = Convert.ToBase64String(image.Bytes)
                }
            });
        if (input.Text.Length > 0) content.Add(new JsonObject { ["type"] = "text", ["text"] = input.Text });
        return content;
    }

    // ---- mid-run -----------------------------------------------------------------------------

    private (Session Session, Turn Turn)? Active(ExternalAgentRun run) =>
        _sessions.TryGetValue(run.ConversationId, out var session) && session.Turn is { } turn && ReferenceEquals(turn.Run, run)
            ? (session, turn)
            : null;

    public void Steer(ExternalAgentRun run, InjectedMessageDelta message)
    {
        if (Active(run) is not { Session: { ReportsDelivery: true, Process: { } process } } active)
        {
            run.TryQueue(message, steer: true);
            return;
        }
        var uuid = message.Id ?? Guid.NewGuid().ToString();
        active.Turn.Queued[uuid] = message.Text;
        _ = process.SendUserAsync(uuid, Content(new(message.Text, [])));
    }

    public async Task<bool> WithdrawSteerAsync(ExternalAgentRun run, InjectedMessageDelta message, CancellationToken ct)
    {
        if (run.TryUnqueue(message)) return true;
        if (Active(run) is not { Session.Process: { } process } active) return false;
        var uuid = message.Id ?? active.Turn.Queued.FirstOrDefault(q => q.Key != active.Turn.OpeningId && q.Value == message.Text).Key;
        if (uuid is null || !active.Turn.Queued.ContainsKey(uuid)) return false;
        var answer = await process.ControlAsync(new() { ["subtype"] = "cancel_async_message", ["message_uuid"] = uuid }, ct).ConfigureAwait(false);
        if (!answer.True("cancelled")) return false;
        // command_lifecycle may have removed the entry before the control response.
        active.Turn.Queued.TryRemove(uuid, out _);
        return true;
    }

    public async Task<bool> ApplyModeAsync(ExternalAgentRun run, ToolPermissionMode mode, CancellationToken ct)
    {
        if (Active(run) is { Session.Process: { } process } && !run.PlanMode)
            await SetModeAsync(process, PermissionMode(mode, false), ct).ConfigureAwait(false);
        run.Mode = mode;
        return true;
    }

    // ---- events --------------------------------------------------------------------------------

    public async Task StopBackgroundAsync(string conversationId, string taskId)
    {
        if (_sessions.TryGetValue(conversationId, out var session) && session.Process is { IsRunning: true } process
            && session.Background.Contains(taskId) && session.Turn is { } turn)
        {
            await process.ControlAsync(new() { ["subtype"] = "stop_task", ["task_id"] = taskId }, CancellationToken.None)
                .ConfigureAwait(false);
            lock (session.Gate)
                if (session.Turn == turn) turn.StopConfirmed.Add(taskId);
        }
    }

    // Claude can initiate another turn even when no task was listed at the
    // preceding result. The output channel buffers it until the UI attaches.
    private Turn? ContinueIdle(Session session)
    {
        if (session.Turn is { } active) return active;
        if (session.NextReply is not { } run || ReplyStarted is not { } start) return null;
        session.Idle?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        session.NextReply = null;
        var turn = session.Turn = new Turn(run);
        start(run, ct => DriveAsync(session, turn, true, ct));
        return turn;
    }

    private void OnMessage(Session session, JsonElement message)
    {
        lock (session.Gate) ProcessMessage(session, message);
    }

    private void ProcessMessage(Session session, JsonElement message)
    {
        var type = message.Str("type");
        if (type == "command_lifecycle") session.ReportsDelivery = true;
        var turn = session.Turn;
        if (turn is null && type is "stream_event" or "assistant" && message.Str("parent_tool_use_id") is null)
            turn = ContinueIdle(session);
        if (type == "system" && message.Str("subtype") == "background_tasks_changed" && message.Array("tasks") is { } tasks)
        {
            var previous = session.Background;
            session.Background = tasks.EnumerateArray().Select(t => t.Str("task_id")).OfType<string>().ToArray();
            if (turn is null)
            {
                if (session.Background.Length == 0) session.Idle?.Change(IdleLimit, Timeout.InfiniteTimeSpan);
                return;
            }
            foreach (var task in tasks.EnumerateArray())
                if (task.Str("task_id") is { } id && !previous.Contains(id))
                {
                    turn.Removed.Remove(id);
                    var label = turn.Children.Add(id) ? task.Str("description") ?? "Claude Code" : null;
                    UpdateChild(turn, message, id, "running", label, toolId: task.Str("tool_use_id"), background: true);
                }
            foreach (var id in previous.Except(session.Background))
                if (turn.Children.Contains(id) && turn.Removed.Add(id))
                    _ = FinishMissingNotificationAsync(session, turn, message, id);
            if (CanSettle(session, turn)) turn.Results.Writer.TryWrite(default);
            return;
        }
        if (type == "system" && message.Str("subtype") == "task_notification" &&
            message.Str("task_id") is { } late && message.Str("session_id") == session.SessionId &&
            session.Unconfirmed.Remove(late, out var pending))
        {
            pending.TrySetResult(message.Str("status") switch
            {
                "completed" => "completed", "failed" => "failed", "stopped" => "stopped", _ => "unknown"
            });
            return;
        }
        if (turn is null) return;
        if (type == "system" && message.Str("subtype") == "task_notification"
            && message.Str("task_id") is { } ended && (turn.Removed.Remove(ended) || session.Background.Contains(ended)))
        {
            if (message.Str("status") != "stopped") turn.AwaitingReply = true;
            OnSystem(turn, message);
            if (CanSettle(session, turn)) turn.Results.Writer.TryWrite(default);
            return;
        }
        if (turn.BetweenReplies && message.Str("parent_tool_use_id") is null && type is "stream_event" or "assistant")
        {
            turn.BetweenReplies = false;
            turn.Run.Injected(new(string.Empty));
        }
        Show(turn, message);
    }

    // A disappearing task alone does not prove cancellation. Give a trailing
    // notification time to supply its status before releasing the stream.
    private static async Task FinishMissingNotificationAsync(Session session, Turn turn, JsonElement message, string id)
    {
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        lock (session.Gate)
        {
            if (session.Turn != turn || !turn.Removed.Remove(id)) return;
            if (turn.Children.Remove(id))
            {
                if (turn.StopConfirmed.Contains(id)) UpdateChild(turn, message, id, "stopped");
                else
                {
                    var pending = session.Unconfirmed[id] = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    UpdateChild(turn, message, id, "unknown", resolution: pending.Task);
                }
            }
            if (CanSettle(session, turn)) turn.Results.Writer.TryWrite(default);
        }
    }

    private static void Show(Turn turn, JsonElement message)
    {
        // What a subagent says stays with it; its row shows what it is working on.
        if (message.Str("parent_tool_use_id") is { } parent)
        {
            ShowSubagent(turn, parent, message);
            return;
        }
        switch (message.Str("type"))
        {
            case "stream_event" when message.Obj("event") is { } e:
                OnStream(turn, e);
                break;
            case "assistant" when message.Obj("message") is { } reply:
                OnAssistant(turn, reply);
                break;
            case "user" when message.Obj("message")?.Array("content") is { } content:
                var declined = IsDeclined(message);
                foreach (var block in content.EnumerateArray())
                    if (block.Str("type") == "tool_result" && block.Str("tool_use_id") is { } id && turn.Tools.TryRemove(id, out var tool))
                    {
                        var result = message.Obj("tool_use_result") ?? default;
                        turn.Run.Tool(ClaudeItems.Finish(tool, block, result, declined, turn.Run.Options.WorkingDirectory));
                        if (tool.Name == AgentTools.Task && result.Str("agentId") is { } child)
                        {
                            var status = block.True("is_error") ? "failed" : result.Str("status") == "async_launched" ? "running" : "completed";
                            UpdateChild(turn, message, child, status, toolId: id, model: result.Str("resolvedModel"), tools: result.Long("totalToolUseCount"));
                        }
                    }
                break;
            case "command_lifecycle" when message.Str("command_uuid") is { } uuid:
                // Read by the agent, or dropped by an interrupt; either way no longer waiting.
                if (message.Str("state") == "started" && turn.Queued.TryRemove(uuid, out var text))
                {
                    turn.BetweenReplies = false;
                    if (uuid != turn.OpeningId) turn.Run.Injected(new(text, uuid));
                }
                else if (message.Str("state") == "cancelled") turn.Queued.TryRemove(uuid, out _);
                break;
            case "system":
                OnSystem(turn, message);
                break;
            case "result":
                turn.BetweenReplies = true;
                turn.AwaitingReply = false;
                turn.Results.Writer.TryWrite(message);
                break;
        }
    }

    private static bool IsDeclined(JsonElement message) => message.Array("tool_result_meta") is { } meta
        && meta.EnumerateArray().Any(m => m.Str("non_execution_kind") is "user-rejected" or "permission-rule");

    private static void OnStream(Turn turn, JsonElement e)
    {
        var run = turn.Run;
        switch (e.Str("type"))
        {
            case "message_start" when e.Obj("message") is { } message:
                turn.MessageId = message.Str("id");
                if (message.Obj("usage") is { } usage)
                    turn.ContextTokens = (int)((usage.Long("input_tokens") ?? 0) + (usage.Long("cache_read_input_tokens") ?? 0)
                        + (usage.Long("cache_creation_input_tokens") ?? 0));
                break;
            case "content_block_start" when e.Obj("content_block") is { } block:
                if (turn.MessageId is not null) turn.Streamed.Add(turn.MessageId);
                if (block.Str("type") == "text") run.BreakText();
                else if (block.Str("type") == "thinking") run.BreakThinking();
                // While planning the only file it writes is the plan, whose path is not known yet.
                else if (block.Str("type") == "tool_use" && ClaudeItems.ToTool(block, null) is { } tool
                    && !(run.PlanMode && tool.Name == AgentTools.Edit))
                    run.Tool(tool with { Status = "preparing", ArgumentsJson = null });
                break;
            case "content_block_delta" when e.Obj("delta") is { } delta:
                if (delta.Str("type") == "text_delta") run.Text(delta.Str("text"));
                else if (delta.Str("type") == "thinking_delta") run.Thinking(delta.Str("thinking"));
                break;
            case "message_delta" when e.Obj("usage")?.Long("output_tokens") is { } output:
                turn.ContextTokens += (int)output;
                break;
        }
    }

    /// <summary>A finished block. Text already came as it was written, except for what
    /// Claude Code says itself (a command's output, an API error).</summary>
    private static void OnAssistant(Turn turn, JsonElement message)
    {
        var run = turn.Run;
        var streamed = message.Str("id") is { } id && turn.Streamed.Contains(id);
        foreach (var block in message.Array("content")?.EnumerateArray() ?? default)
        {
            switch (block.Str("type"))
            {
                case "text" when !streamed:
                    run.BreakText();
                    run.Text(block.Str("text"));
                    break;
                case "thinking" when !streamed:
                    run.BreakThinking();
                    run.Thinking(block.Str("thinking"));
                    break;
                case "tool_use" when ClaudeItems.ToTool(block, run.Options.WorkingDirectory) is { } tool:
                    turn.Tools[tool.Id] = tool;
                    run.Tool(tool);
                    break;
            }
        }
    }

    private static void ShowSubagent(Turn turn, string parent, JsonElement message)
    {
        if (message.Str("type") != "assistant" || !turn.Tools.TryGetValue(parent, out var row)) return;
        foreach (var block in message.Obj("message")?.Array("content")?.EnumerateArray() ?? default)
            if (block.Str("type") == "tool_use")
                turn.Run.Tool(row with { Summary = block.Str("name") });
    }

    private static void UpdateChild(Turn turn, JsonElement message, string child, string status,
        string? label = null, string? model = null, long? tools = null, string? step = null, string? toolId = null, bool background = false,
        Task<string>? resolution = null)
    {
        if (message.Str("session_id") is not { Length: > 0 } sessionId) return;
        var agent = new JsonObject { ["id"] = child, ["status"] = status };
        if (toolId is not null) agent["tool_id"] = toolId;
        if (background) agent["background"] = true;
        if (label is not null)
        {
            agent["label"] = label;
            agent["started_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        if (status != "running") agent["ended_at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (model is not null) agent["model"] = model;
        if (tools is not null) agent["tools"] = tools;
        if (step is not null) agent["step"] = step;
        turn.Run.Emit(new ChatChunk(Subagents: new JsonObject
        {
            ["batch"] = "claude:" + sessionId, ["agents"] = new JsonArray(agent)
        }) { ChildResolution = resolution });
    }

    private static void OnSystem(Turn turn, JsonElement message)
    {
        var run = turn.Run;
        switch (message.Str("subtype"))
        {
            case "task_started" when message.Str("task_type") == "local_agent" && message.Long("spawn_depth") is not > 1
                && message.Str("task_id") is { } child:
                turn.Children.Add(child);
                UpdateChild(turn, message, child, "running", message.Str("description") ?? "Claude Code", toolId: message.Str("tool_use_id"));
                break;
            case "task_progress" when message.Str("task_id") is { } child && turn.Children.Contains(child):
                UpdateChild(turn, message, child, "running", tools: message.Obj("usage")?.Long("tool_uses"),
                    step: message.Str("last_tool_name") ?? message.Str("description"));
                break;
            case "task_notification" when message.Str("task_id") is { } child && turn.Children.Remove(child):
                UpdateChild(turn, message, child, message.Str("status") switch
                {
                    "completed" => "completed", "failed" => "failed", _ => "stopped"
                }, tools: message.Obj("usage")?.Long("tool_uses"));
                break;
            case "status" when message.Str("status") == "compacting":
                run.Emit(new ChatChunk(Compaction: new(false)));
                break;
            case "compact_boundary":
                run.Emit(new ChatChunk(Compaction: new(true, TokensBefore: (int)(message.Obj("compact_metadata")?.Long("pre_tokens") ?? 0))));
                break;
            case "api_retry":
                run.Emit(new ChatChunk(Pending: new("正在重试")));
                break;
        }
    }

    // ---- requests --------------------------------------------------------------------------------

    private async Task<JsonObject> OnPermissionAsync(Session session, JsonElement request, CancellationToken withdrawn)
    {
        Turn turn;
        lock (session.Gate)
        {
            turn = ContinueIdle(session) ?? throw new ExternalAgentException("此对话已结束。");
            if (turn.BetweenReplies) turn.AwaitingReply = true;
        }
        var run = turn.Run;
        var tool = request.Str("tool_name") ?? string.Empty;
        var input = request.Obj("input") ?? default;
        var rowId = request.Str("tool_use_id") ?? Guid.NewGuid().ToString("N");

        if (tool == "AskUserQuestion")
        {
            var questions = ClaudeItems.Questions(input);
            var result = await run.AskAsync(rowId, questions, withdrawn).ConfigureAwait(false);
            var answers = new JsonObject();
            foreach (var given in result.Answers)
                answers[questions.First(q => q.Id == given.Id).Question] = string.Join(", ", ExternalAgentRun.AnswerText(given));
            var answered = JsonNode.Parse(input.GetRawText())!.AsObject();
            answered["answers"] = answers;
            return new JsonObject { ["behavior"] = "allow", ["updatedInput"] = answered };
        }

        var isPlan = tool == "ExitPlanMode";
        if (isPlan)
        {
            run.BreakText();
            run.Text(input.Str("plan"));
        }
        var grant = isPlan ? null : SessionGrant(request);
        var changes = ClaudeItems.Changes(tool, input);
        var kind = isPlan ? AgentApprovalKind.Plan : changes.Count > 0 ? AgentApprovalKind.FileChange
            : tool is "Bash" or "PowerShell" ? AgentApprovalKind.Command : AgentApprovalKind.Tool;
        var answer = await run.ApproveAsync(new(
            request.Str("tool_use_id") ?? rowId,
            run.ConversationId,
            kind,
            run.AgentName,
            Command: input.Str("command"),
            WorkingDirectory: run.Options.WorkingDirectory,
            Changes: changes,
            ToolName: ClaudeItems.ToTool(ToolUse(rowId, tool, input), null)?.Label ?? tool,
            ArgumentsJson: kind == AgentApprovalKind.Tool && input.ValueKind == JsonValueKind.Object ? input.GetRawText() : null,
            Plan: input.Str("plan"),
            Reason: request.Str("description") is { } description && description != input.Str("file_path") ? description : null,
            SessionGrant: grant?.Label), withdrawn).ConfigureAwait(false);

        switch (answer.Decision)
        {
            case AgentApprovalDecision.AllowOnce:
                return new JsonObject { ["behavior"] = "allow", ["updatedInput"] = JsonNode.Parse(input.GetRawText()) };
            case AgentApprovalDecision.AllowSession:
                return new JsonObject
                {
                    ["behavior"] = "allow",
                    ["updatedInput"] = JsonNode.Parse(input.GetRawText()),
                    ["updatedPermissions"] = grant!.Value.Updates
                };
            case AgentApprovalDecision.ApprovePlan or AgentApprovalDecision.ApprovePlanAutoReview:
                if (run.Options.Mcp is { } mcp)
                    await RefreshPlanToolsAsync(session, mcp, withdrawn).ConfigureAwait(false);
                else
                    withdrawn.ThrowIfCancellationRequested();
                run.PlanMode = false;
                run.Mode = answer.Decision == AgentApprovalDecision.ApprovePlan ? ToolPermissionMode.Approval : ToolPermissionMode.AutoReview;
                run.State(new(ApprovalMode: run.Mode, PlanMode: false));
                return new JsonObject
                {
                    ["behavior"] = "allow",
                    ["updatedInput"] = JsonNode.Parse(input.GetRawText()),
                    ["updatedPermissions"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "setMode", ["mode"] = PermissionMode(run.Mode, false), ["destination"] = "session"
                    })
                };
            default:
                // Without a note the turn ends there; with one the agent carries on from it.
                var stop = string.IsNullOrWhiteSpace(answer.Note);
                turn.Declined |= stop;
                return new JsonObject
                {
                    ["behavior"] = "deny",
                    ["message"] = stop ? "The user declined." : answer.Note!.Trim(),
                    ["interrupt"] = stop
                };
        }
    }

    private static async Task RefreshPlanToolsAsync(Session session, AgentMcpEndpoint mcp, CancellationToken withdrawn)
    {
        using var reconnect = CancellationTokenSource.CreateLinkedTokenSource(withdrawn);
        reconnect.CancelAfter(ReconnectLimit);
        AgentDispatch? dispatch = null;
        var refreshed = false;
        try
        {
            dispatch = await mcp.ResolveAsync().AsTask().WaitAsync(reconnect.Token).ConfigureAwait(false);
            withdrawn.ThrowIfCancellationRequested();
            if (dispatch is not { Plan: true }) return;
            dispatch.PreviewExecutionTools = true;
            await session.Process!.ControlAsync(new()
            {
                ["subtype"] = "mcp_reconnect", ["serverName"] = "molagpt"
            }, reconnect.Token).ConfigureAwait(false);
            refreshed = true;
        }
        catch (OperationCanceledException) when (!withdrawn.IsCancellationRequested)
        {
            Trace.TraceWarning("Claude MCP reconnect timed out after plan approval.");
        }
        catch (ExternalAgentException ex)
        {
            Trace.TraceWarning("Claude MCP reconnect failed after plan approval: {0}", ex.Message);
        }
        finally
        {
            if (dispatch is not null) dispatch.PreviewExecutionTools = false;
            // A withdrawn refresh may still have changed Claude's cached tool list.
            if (withdrawn.IsCancellationRequested) session.McpTools = [];
        }
        withdrawn.ThrowIfCancellationRequested();
        if (dispatch is null) return;
        mcp.ApprovePlan(dispatch);
        if (refreshed) session.McpTools = mcp.Tools;
    }

    private static JsonElement ToolUse(string id, string name, JsonElement input) => JsonSerializer.SerializeToElement(new JsonObject
    {
        ["id"] = id, ["name"] = name,
        ["input"] = input.ValueKind == JsonValueKind.Object ? JsonNode.Parse(input.GetRawText()) : null
    });

    /// <summary>What Claude Code offers to stop asking about, kept to this session: left
    /// as offered, a command rule would be saved to the project's settings.</summary>
    private static (string Label, JsonArray Updates)? SessionGrant(JsonElement request)
    {
        if (request.True("suppress_always_allow_rule") || request.Array("permission_suggestions") is not { } offered) return null;
        var rules = offered.EnumerateArray().Where(s => s.Str("type") == "addRules").ToArray();
        // With a rule for this very call there is no need to loosen the mode as well.
        var chosen = offered.EnumerateArray().Where(s => s.Str("type") != "setMode" || rules.Length == 0).ToArray();
        if (chosen.Length == 0) return null;

        var updates = new JsonArray();
        foreach (var suggestion in chosen)
        {
            var update = JsonNode.Parse(suggestion.GetRawText())!.AsObject();
            update["destination"] = "session";
            updates.Add(update);
        }
        var covered = rules.SelectMany(r => r.Array("rules")?.EnumerateArray() ?? default)
            .Select(r => r.Str("ruleContent") ?? r.Str("toolName")).OfType<string>().Distinct().ToArray();
        return (covered.Length > 0 ? string.Join("、", covered) : "编辑文件", updates);
    }

    // ---- sessions on disk ------------------------------------------------------------------------

    public async IAsyncEnumerable<ExternalAgentSession> ListSessionsAsync(
        string folder, [EnumeratorCancellation] CancellationToken ct)
    {
        var sessions = await Task.Run(() => ClaudeSessionFiles.List(ClaudeSessionFiles.ConfigFolder, folder), ct).ConfigureAwait(false);
        foreach (var session in sessions) yield return session;
    }

    public Task<IReadOnlyList<ExternalAgentHistoryMessage>> ReadSessionAsync(string folder, string sessionId, CancellationToken ct) =>
        Task.Run(() => ClaudeSessionFiles.Read(ClaudeSessionFiles.ConfigFolder, folder, sessionId), ct);
}
