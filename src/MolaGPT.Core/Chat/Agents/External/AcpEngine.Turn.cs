using System.Text.Json;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;
using DiagnosticLog = MolaGPT.Desktop.Services.DiagnosticLog;

namespace MolaGPT.Core.Chat.Agents.External;

internal sealed partial class AcpEngine
{
    public async Task RunAsync(ExternalAgentRun run, CancellationToken ct)
    {
        using var lease = await RentAsync(ct).ConfigureAwait(false);
        var server = lease.Server;
        var options = run.Options;
        if (!_vision && run.Input.Images.Count != 0) throw new ExternalAgentException($"{Name} 不支持图片输入。");
        if (!_http && options.Mcp != null) throw new ExternalAgentException($"{Name} 不支持 HTTP MCP。");
        var id = options.SessionId;
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        setup.CancelAfter(TimeSpan.FromSeconds(45));
        IdleSession? idle = null;
        if (DeepSeek)
        {
            string? replaced = null;
            lock (_routing)
            {
                if (id != null && _idleSessions.TryGetValue(id, out idle))
                {
                    if (idle.Next.ConversationId != run.ConversationId)
                        throw new ExternalAgentException("此会话正在使用中，请稍后重试。");
                    _idleSessions.Remove(id);
                }
                else
                {
                    // Retry and reset can replace the CLI session of a conversation.
                    replaced = _idleSessions.FirstOrDefault(s => s.Value.Next.ConversationId == run.ConversationId).Key;
                    if (replaced != null) _idleSessions.Remove(replaced);
                }
            }
            if (replaced != null) await CloseAsync(server, replaced).ConfigureAwait(false);
            if (id != null && idle != null && (idle.Next.Options.WorkingDirectory != options.WorkingDirectory
                || idle.Next.Options.Mcp != options.Mcp))
            {
                await CloseAsync(server, id).ConfigureAwait(false);
                idle = null;
            }
        }
        var config = idle?.Config ?? await OpenAsync(server, options, id, setup.Token).ConfigureAwait(false);
        id ??= config.Str("sessionId") ?? throw new ExternalAgentException($"{Name} 未返回会话编号。");
        if (options.SessionId is null) run.State(new(SessionId: id));
        await RunSessionAsync(server, run, id, config, idle != null, false, setup.Token, ct).ConfigureAwait(false);
    }

    // Keep a fresh output buffer, without retaining the preceding prompt or images.
    private sealed class IdleSession(ExternalAgentRun next, JsonElement config)
    {
        public ExternalAgentRun Next { get; } = next;
        public JsonElement Config { get; private set; } = config;
        private AcpItems? _reads;

        public bool StartsReply(JsonElement update)
        {
            // Thoughts and job reads may be the only notices sent. Buffer
            // them for the next committed message without claiming a stream.
            switch (update.Str("sessionUpdate"))
            {
                case "config_option_update":
                    Config = update;
                    break;
                case "agent_thought_chunk":
                    Next.Thinking(update.Obj("content")?.Str("text"));
                    break;
                case "agent_message_chunk":
                    return !string.IsNullOrEmpty(update.Obj("content")?.Str("text"));
                case "tool_call" when update.Str("title") is not ("job_output" or "job_list"):
                    return true;
                case "tool_call" or "tool_call_update":
                    _reads ??= new(Next.Options.WorkingDirectory);
                    if (_reads.Update(update) is { } row) Next.Tool(row);
                    break;
            }
            return false;
        }
    }

    // Invoked synchronously by ExternalAgentProvider.StartReply on the reader.
    // Register the new turn before routing the update that woke it.
    private async Task ContinueAsync(string id, IdleSession idle, CancellationToken ct)
    {
        var server = _server!;
        Interlocked.Increment(ref _users);
        using var lease = new Lease(this, server);
        await RunSessionAsync(server, idle.Next, id, idle.Config, true, true, ct, ct).ConfigureAwait(false);
    }

    private async Task RunSessionAsync(JsonRpcProcess server, ExternalAgentRun run, string id, JsonElement config,
        bool keepOpen, bool automatic, CancellationToken setup, CancellationToken ct)
    {
        using var turn = new Turn(this, server, run, id, ct);
        if (!_sessions.TryAdd(id, turn)) throw new ExternalAgentException("此会话的上一轮尚未结束。");
        _turns[run.ConversationId] = turn;
        _updates[id] = turn.Receive;
        var parked = false;
        try
        {
            if (!automatic) config = await ConfigureAsync(turn, config, setup).ConfigureAwait(false);
            await turn.DriveAsync(automatic).ConfigureAwait(false);
            parked = DeepSeek && (keepOpen || turn.StartedBackgroundCommand) && run.IsSettled
                && !ct.IsCancellationRequested && !run.Stopping;
        }
        catch (ExternalAgentException ex) when (ex.Message.Contains("no API key", StringComparison.OrdinalIgnoreCase))
        {
            throw new ExternalAgentException("当前模型未配置 API Key，请在 DeepSeek Harness 中配置或选择账号模型。", ex);
        }
        catch (ExternalAgentException ex) when (ex.Message.Contains("Authentication required") || ex.Message.Contains("ACCOUNT_SIGN_IN_REQUIRED"))
        {
            throw new ExternalAgentException(ExternalAgents.Info(kind).Login, ex);
        }
        finally
        {
            lock (_routing)
            {
                _turns.TryRemove(run.ConversationId, out _);
                _updates.TryRemove(id, out _);
                _sessions.TryRemove(id, out _);
                if (parked && !_disposed && _server == server && _startReply != null)
                    _idleSessions[id] = new(run.NextReply(id), config);
                else parked = false;
            }
            if (!parked) await CloseAsync(server, id).ConfigureAwait(false);
        }
    }

    private async Task<JsonElement> OpenAsync(JsonRpcProcess server, ExternalAgentTurnOptions options, string? id, CancellationToken ct)
    {
        try
        {
            return await server.CallAsync(id is null ? "session/new" : "session/resume",
                Params(options.WorkingDirectory, id, options.Mcp), ct).ConfigureAwait(false);
        }
        catch (ExternalAgentException ex) when (id != null)
        {
            throw ResumeFailure(ex);
        }
    }

    private ExternalAgentException ResumeFailure(ExternalAgentException ex)
    {
        var message = ex.Message;
        var reason = message switch
        {
            _ when message.Contains("active write handle") || message.Contains("already active") =>
                "此会话正在使用中，请稍后重试。",
            _ when message.Contains("cwd does not match") =>
                "无法恢复会话，请确认项目目录与上次使用的目录一致。",
            _ when message.Contains("session is not resumable") || message.Contains("Session not found", StringComparison.OrdinalIgnoreCase) =>
                $"无法恢复会话，请确认 {Name} 中的原会话仍然可用。",
            _ when message.Contains("Authentication required") || message.Contains("ACCOUNT_SIGN_IN_REQUIRED") => ExternalAgents.Info(kind).Login,
            _ => $"{Name} 无法恢复会话，请稍后重试。"
        };
        DiagnosticLog.WriteFailure("external", $"resume {kind}", ex);
        return new(reason, ex);
    }

    public void Steer(ExternalAgentRun run, InjectedMessageDelta message)
    {
        if (!_turns.TryGetValue(run.ConversationId, out var turn) || !turn.Steer(message))
            run.TryQueue(message, steer: true);
    }

    public Task<bool> WithdrawSteerAsync(ExternalAgentRun run, InjectedMessageDelta message, CancellationToken ct) =>
        Task.FromResult(run.TryUnqueue(message));

    public async Task<bool> ApplyModeAsync(ExternalAgentRun run, ToolPermissionMode mode, CancellationToken ct)
    {
        if (!_turns.TryGetValue(run.ConversationId, out var turn))
        {
            run.Mode = mode;
            return true;
        }
        await turn.ModeAsync(mode, ct).ConfigureAwait(false);
        return true;
    }

    private sealed class Turn(AcpEngine engine, JsonRpcProcess server, ExternalAgentRun run, string id, CancellationToken ct) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly SemaphoreSlim _changing = new(1, 1);
        private readonly AcpItems _items = new(run.Options.WorkingDirectory);
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        private readonly List<Task<JsonElement>> _prompts = [];
        private string? _message;
        private string? _thought;
        private string? _plan;
        private bool _planArtifact;
        private string? _note;
        private bool _rejected;
        private readonly TaskCompletionSource _denied = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _accepting;
        private TaskCompletionSource<JsonElement>? _automatic;
        private readonly HashSet<string> _activeTools = [];
        private readonly HashSet<string> _planTools = [];
        private readonly HashSet<string> _questionTools = [];
        private readonly System.Text.StringBuilder _planText = new();
        public bool StartedBackgroundCommand => _items.StartedBackgroundCommand;
        private (string Id, UserQuestion[] Questions)? _question;
        public ExternalAgentRun Run => run;
        public bool Auto { get; set; }

        public Task<JsonElement> SetAsync(string option, string value, CancellationToken token) =>
            server.CallAsync("session/set_config_option", new()
            {
                ["sessionId"] = id, ["configId"] = option, ["value"] = value
            }, token);

        public async Task ModeAsync(ToolPermissionMode mode, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await _changing.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (!Auto && mode == ToolPermissionMode.AutoReview) mode = ToolPermissionMode.Approval;
                if (mode != ToolPermissionMode.FullAccess) run.Mode = mode;
                if (!engine.DeepSeek)
                    await server.CallAsync("session/set_mode", new()
                    {
                        ["sessionId"] = id,
                        ["modeId"] = run.PlanMode ? "plan" : mode == ToolPermissionMode.AutoReview ? "auto" : "default"
                    }, timeout.Token).ConfigureAwait(false);
                run.Mode = mode;
            }
            finally { _changing.Release(); }
        }

        public void Receive(JsonElement u)
        {
            var text = u.Obj("content")?.Str("text");
            var message = u.Str("messageId");
            lock (_gate)
            {
                switch (u.Str("sessionUpdate"))
                {
                    case "agent_message_chunk":
                        if (_question != null && message is null) break;
                        if (message != null && message != _message)
                        {
                            run.BreakText();
                            _message = message;
                            if (!engine.DeepSeek) run.Emit(new ChatChunk { AgentMessageId = message });
                        }
                        run.Text(text);
                        if (!engine.DeepSeek && run.PlanMode) _planText.Append(text);
                        // DSH sends committed message blocks, not token deltas.
                        if (!string.IsNullOrEmpty(text) && _activeTools.Count == 0) _automatic?.TrySetResult(default);
                        break;
                    case "agent_thought_chunk":
                        if (message != null && message != _thought) run.BreakThinking();
                        _thought = message;
                        run.Thinking(text);
                        break;
                    case "usage_update":
                        run.Emit(new(ContextUsage: new((int?)u.Long("used"), (int)(u.Long("size") ?? 0))));
                        break;
                    case "tool_call" or "tool_call_update":
                        var callId = u.Str("toolCallId");
                        if (!engine.DeepSeek && run.PlanMode
                            && (AcpItems.IsPlan(u, out var plan) || callId != null && _planTools.Contains(callId) && AcpItems.TryReadPlan(u, out plan)))
                        {
                            if (callId != null) _planTools.Add(callId);
                            _planArtifact = true;
                            if (!string.IsNullOrWhiteSpace(plan)) _plan = plan;
                            break;
                        }
                        if (u.Str("name") == "ask_question" || callId != null && _questionTools.Contains(callId))
                        {
                            if (callId != null) _questionTools.Add(callId);
                            if (u.Str("status") == "pending" && AcpItems.Questions(u) is { Length: > 0 } questions)
                                _question = (callId!, questions);
                            break;
                        }
                        if (_items.Update(u) is { } tool)
                        {
                            run.Tool(ct.IsCancellationRequested && tool.Status is "failed" or "declined"
                                ? tool with { Status = "cancelled" } : tool);
                            if (_automatic != null)
                            {
                                if (tool.Status == "running") _activeTools.Add(tool.Id);
                                else if (_activeTools.Remove(tool.Id) && _activeTools.Count == 0)
                                    _automatic.TrySetResult(default);
                            }
                            if (tool.Status == "declined" && _rejected && string.IsNullOrEmpty(_note))
                                _denied.TrySetResult();
                        }
                        break;
                }
            }
        }

        public static JsonObject Cancelled() => new() { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };

        public async Task<JsonNode> ApproveAsync(JsonElement p, CancellationToken disconnected)
        {
            if (p.Obj("toolCall") is not { } tool || tool.Str("toolCallId") is not { } key
                || p.Array("options") is not { } options) return Cancelled();
            string? Choice(string kind) => options.EnumerateArray().FirstOrDefault(o => o.Str("kind") == kind).Str("optionId");
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(disconnected, _stop.Token);
            AgentApprovalRequest request;
            lock (_gate)
            {
                if (_rejected || waiting.IsCancellationRequested) return Cancelled();
                request = _items.Approval(tool, run, Choice("allow_always") != null);
            }
            AgentApprovalAnswer answer;
            try { answer = await run.ApproveAsync(request, waiting.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return Cancelled(); }
            if (waiting.IsCancellationRequested) return Cancelled();
            var option = answer.Decision switch
            {
                AgentApprovalDecision.AllowOnce => Choice("allow_once"),
                AgentApprovalDecision.AllowSession => Choice("allow_always"),
                _ => Choice("reject_once")
            };
            if (answer.Decision == AgentApprovalDecision.Deny)
            {
                lock (_gate)
                {
                    _items.Decline(key);
                    _rejected = true;
                    _note = answer.Note?.Trim();
                }
            }
            return option is null ? Cancelled() : new JsonObject
            {
                ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = option }
            };
        }

        public bool Steer(InjectedMessageDelta input)
        {
            lock (_gate)
            {
                if (engine.DeepSeek) return false;
                if (!_accepting || _question != null || _rejected || _stop.IsCancellationRequested) return false;
                run.Injected(input);
                Send(new(input.Text, []));
                return true;
            }
        }

        private void Send(AgentInput input)
        {
            var blocks = new JsonArray();
            if (input.Text.Length > 0) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = input.Text });
            foreach (var image in input.Images)
                blocks.Add(new JsonObject
                {
                    ["type"] = "image", ["mimeType"] = image.MimeType, ["data"] = Convert.ToBase64String(image.Bytes)
                });
            _prompts.Add(server.CallAsync("session/prompt", new()
            {
                ["sessionId"] = id, ["prompt"] = blocks
            }, CancellationToken.None));
        }

        private async Task CancelAsync()
        {
            run.Stopping = ct.IsCancellationRequested;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await server.WriteAsync(new()
                {
                    ["method"] = "session/cancel", ["params"] = new JsonObject { ["sessionId"] = id }
                }, timeout.Token).ConfigureAwait(false);
                _automatic?.TrySetResult(default);
                await Task.WhenAll(_prompts).WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) { DiagnosticLog.WriteFailure("external", "ACP cancel", ex); }
        }

        private async Task<AgentInput?> DecidePlanAsync(string plan)
        {
            if (_plan != null && !_planText.ToString().Contains(plan, StringComparison.Ordinal))
            {
                run.BreakText();
                run.Text(plan);
            }
            var answer = await run.ApproveAsync(new(Guid.NewGuid().ToString("N"), run.ConversationId,
                AgentApprovalKind.Plan, run.AgentName, Plan: plan, AllowPlanAuto: Auto), ct).ConfigureAwait(false);
            if (answer.Decision == AgentApprovalDecision.Deny && !string.IsNullOrWhiteSpace(answer.Note))
            {
                var feedback = answer.Note.Trim();
                run.Injected(new(feedback));
                return new(feedback, []);
            }
            if (answer.Decision is not (AgentApprovalDecision.ApprovePlan or AgentApprovalDecision.ApprovePlanAutoReview))
                return null;

            ct.ThrowIfCancellationRequested();
            run.PlanMode = false;
            run.Mode = answer.Decision == AgentApprovalDecision.ApprovePlan ? ToolPermissionMode.Approval : ToolPermissionMode.AutoReview;
            if (run.Options.Mcp is { } mcp)
            {
                // agy discovers MCP tools on session open. Rebind after the
                // user has approved access to the execution tools.
                await CloseAsync(server, id).ConfigureAwait(false);
                mcp.ApprovePlan();
                using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                setup.CancelAfter(TimeSpan.FromSeconds(45));
                var config = await engine.OpenAsync(server, run.Options, id, setup.Token).ConfigureAwait(false);
                await engine.ConfigureAsync(this, config, setup.Token).ConfigureAwait(false);
            }
            else await ModeAsync(run.Mode, ct).ConfigureAwait(false);
            run.State(new(ApprovalMode: run.Mode, PlanMode: false));
            return new("Implement the approved plan.", []);
        }

        public async Task DriveAsync(bool automatic)
        {
            var next = run.Input;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    _prompts.Clear();
                    _plan = null;
                    _planArtifact = false;
                    _planText.Clear();
                    if (automatic)
                    {
                        _automatic = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        _prompts.Add(_automatic.Task);
                        automatic = false;
                    }
                    else Send(next);
                    _accepting = true;
                    if (!engine.DeepSeek)
                        while (run.TakeDeferredSteer() is { } steer)
                        {
                            run.Injected(steer);
                            Send(new(steer.Text, []));
                        }
                }
                JsonElement result;
                try
                {
                    // A steering prompt completes its predecessor. Only the last
                    // response owns the end of the turn and its final usage.
                    for (var i = 0; ; i++)
                    {
                        Task<JsonElement> pending;
                        lock (_gate) pending = _prompts[i];
                        var ready = await Task.WhenAny(pending, _denied.Task, server.Exited).WaitAsync(_stop.Token).ConfigureAwait(false);
                        if (ready == server.Exited && _automatic != null) throw new ExternalAgentException("DeepSeek Harness 已退出。");
                        if (ready == _denied.Task)
                        {
                            lock (_gate) _accepting = false;
                            await CancelAsync().ConfigureAwait(false);
                            return;
                        }
                        result = await pending.ConfigureAwait(false);
                        lock (_gate)
                        {
                            if (i + 1 < _prompts.Count) continue;
                            _automatic = null;
                            _accepting = false;
                            break;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    lock (_gate) _accepting = false;
                    await CancelAsync().ConfigureAwait(false);
                    throw;
                }
                ct.ThrowIfCancellationRequested();
                if (result.Obj("usage") is { } usage)
                    run.Emit(new(Usage: new((int?)usage.Long("inputTokens"), (int?)usage.Long("outputTokens"),
                        (int?)usage.Long("totalTokens"), (int?)usage.Long("cachedReadTokens"))));
                if (_rejected)
                {
                    if (string.IsNullOrWhiteSpace(_note)) return;
                    next = new(_note, []);
                    run.Injected(new(_note));
                    _rejected = false;
                    _note = null;
                    continue;
                }
                if (result.Str("stopReason") == "cancelled") return;
                if (result.Str("stopReason") == "max_tokens")
                    throw new ExternalAgentException("回答达到模型输出上限。");
                if (_question is { } question)
                {
                    var answers = await run.AskAsync(question.Id, question.Questions, ct).ConfigureAwait(false);
                    next = new(string.Join("\n", answers.Answers.Select(a => string.Join(", ", ExternalAgentRun.AnswerText(a)))), []);
                    lock (_gate) _question = null;
                    continue;
                }
                if (!engine.DeepSeek && run.PlanMode && result.Str("stopReason") == "end_turn"
                    && (_planArtifact ? _plan : _planText.ToString().Trim()) is { Length: > 0 } plan)
                {
                    if (await DecidePlanAsync(plan).ConfigureAwait(false) is not { } decision) return;
                    next = decision;
                    continue;
                }
                if (run.NextOrSettle() is not { } follow) return;
                run.Injected(follow);
                next = new(follow.Text, []);
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }
}
