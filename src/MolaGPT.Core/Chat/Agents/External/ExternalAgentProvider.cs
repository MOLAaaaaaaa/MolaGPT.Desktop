using DiagnosticLog = MolaGPT.Desktop.Services.DiagnosticLog;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Agents.External;

public sealed record ExternalAgentProject(string Name, string Path, string ProviderId);

public sealed record ExternalAgentReply(string ConversationId, IAsyncEnumerable<ChatChunk> Chunks,
    CancellationTokenSource Stop, Task Completion);

/// <summary>
/// A local CLI as a chat provider. The agent brings its own model, tools and
/// history; MolaGPT shows the run, passes on what the user says and asks for approval.
/// </summary>
public sealed class ExternalAgentProvider : IAgentRunProvider, IAsyncDisposable
{
    /// <summary>Effort choices come from the CLI, including an explicit off level where available.</summary>
    /// <param name="own">The effort the agent would use by itself.</param>
    internal static ThinkingConfig? Efforts(ThinkingParamKind kind, string[] levels, string? own) => levels.Length == 0
        ? null
        : new(kind, levels, DefaultEffort: own, Mandatory: true);

    /// <summary>The models, starting with the one the agent would use by itself. That may
    /// be one it does not list, such as a model of the user's own endpoint.</summary>
    internal static IReadOnlyList<ProviderModel> StartingWith(string? own, IReadOnlyList<ProviderModel> models)
    {
        if (own is null) return models;
        var first = models.FirstOrDefault(m => m.Id == own) ?? new ProviderModel(own, own, SupportsVision: true);
        return [first, .. models.Where(m => m != first)];
    }

    private readonly IExternalAgentEngine _engine;
    private readonly IExternalAgentHost _host;
    private readonly ConcurrentDictionary<string, ExternalAgentRun> _runs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _probing = new(1, 1);

    public ExternalAgentProvider(ExternalAgentKind agent, IExternalAgentHost host)
        : this(agent, host, agent switch
        {
            ExternalAgentKind.ClaudeCode => new ClaudeEngine(),
            ExternalAgentKind.Codex => new CodexEngine(),
            ExternalAgentKind.DeepSeek or ExternalAgentKind.Antigravity => new AcpEngine(agent),
            _ => throw new ArgumentOutOfRangeException(nameof(agent))
        }) { }

    internal ExternalAgentProvider(ExternalAgentKind agent, IExternalAgentHost host, IExternalAgentEngine engine)
    {
        Agent = agent;
        _host = host;
        _engine = engine;
        engine.AttachReplies(StartReply);
        Models = [new ProviderModel(ExternalAgents.DefaultModelId, DisplayName, SupportsVision: agent != ExternalAgentKind.DeepSeek)];
    }

    public ExternalAgentKind Agent { get; }
    public ExternalAgentFeatures Features => _engine.Features;
    public ToolPermissionMode Normalize(ToolPermissionMode mode) =>
        mode == ToolPermissionMode.AutoReview && !Features.AutoReview ? ToolPermissionMode.Approval : mode;
    public string ManualHint => Agent switch
    {
        ExternalAgentKind.DeepSeek => "项目内可直接操作，扩大写入范围需确认",
        ExternalAgentKind.Antigravity => "按 Antigravity 的权限设置确认命令和文件改动",
        _ => "运行命令、修改文件前需确认"
    };
    public string FullHint => Agent is ExternalAgentKind.DeepSeek or ExternalAgentKind.Antigravity
        ? "自动允许 Agent 发来的操作请求，仍受其自身权限限制" : "所有操作直接执行，不再确认";

    public string Id => ExternalAgents.ProviderIdOf(Agent);
    public string DisplayName => ExternalAgents.NameOf(Agent);
    public ProviderKind Kind => ProviderKind.ExternalAgent;
    /// <summary>The first one is what the agent uses by itself.</summary>
    public IReadOnlyList<ProviderModel> Models { get; private set; }
    public ExternalAgentStatus Status { get; private set; } = new(ExternalAgentAvailability.Unknown);

    // Restore labels only. Installation and sign-in always require a live probe.
    public void RestoreModels(IReadOnlyList<ProviderModel> models)
    {
        if (Status.Availability == ExternalAgentAvailability.Unknown && models.Count > 0
            && models.All(model => !string.IsNullOrEmpty(model?.Id) && !string.IsNullOrEmpty(model.DisplayName)))
            Models = models;
    }

    /// <summary>Raised on any thread when <see cref="Status"/> or <see cref="Models"/> changed.</summary>
    public event Action<ExternalAgentProvider>? Changed;
    public event Action<ExternalAgentReply>? ReplyStarted;

    /// <summary>Look the agent up again: whether it is installed, signed in, and with
    /// which models.</summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        await _probing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var (status, models) = await _engine.ProbeAsync(ct).ConfigureAwait(false);
            DiagnosticLog.Write("external", $"probe agent={Agent} status={status.Availability} models={models.Count}");
            Status = status;
            if (models.Count > 0) Models = models;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            DiagnosticLog.WriteFailure("external", $"probe agent={Agent}", ex);
            Status = Status with { Availability = ExternalAgentAvailability.Failed, Error = ex.Message };
        }
        finally { _probing.Release(); }
        Changed?.Invoke(this);
    }

    public Task<IReadOnlyList<JsonObject>> ListChildrenAsync(string parentId, string folder, CancellationToken ct) =>
        _engine.ListChildrenAsync(parentId, folder, ct);

    public Task<(IReadOnlyList<ExternalAgentHistoryMessage> Messages, string? Status)> ReadChildAsync(
        string parentId, string folder, string id, CancellationToken ct) =>
        _engine.ReadChildAsync(parentId, folder, id, ct);

    public Task<IReadOnlyList<ExternalAgentProject>> ListProjectsAsync(CancellationToken ct) =>
        _engine.ListProjectsAsync(ct);

    public Task<(string? SessionId, ClaudeFork? PendingFork)> ForkAsync(
        string folder, string sessionId, ClaudeFork? pending, IReadOnlyList<string> prompts, bool retry, CancellationToken ct, string? messageId = null) =>
        _engine.ForkAsync(folder, sessionId, pending, prompts, retry, ct, messageId);

    // ---- turns -------------------------------------------------------------------------

    public async IAsyncEnumerable<ChatChunk> StreamChatAsync(ChatRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        var options = request.Agent ?? throw new InvalidOperationException("An external agent turn needs its options.");
        var conversationId = request.ConversationId ?? throw new InvalidOperationException("An external agent turn needs a conversation.");
        var message = request.Messages.LastOrDefault(m => m.Role == ChatMessage.RoleUser);

        var run = new ExternalAgentRun(conversationId, DisplayName, request.ModelId,
            request.ReasoningEffort,
            ToInput(message, options.AttachmentRoot), options with { ApprovalMode = Normalize(options.ApprovalMode) }, _host);
        if (!_runs.TryAdd(conversationId, run)) throw new ExternalAgentException("上一轮尚未结束。");
        var work = DriveAsync(run, ct);
        // The engine ends the output itself, after interrupting the agent on a stop.
        await foreach (var chunk in run.Output.ReadAllAsync(CancellationToken.None).ConfigureAwait(false)) yield return chunk;
        await work.ConfigureAwait(false);
    }

    private void StartReply(ExternalAgentRun run, Func<CancellationToken, Task> resume)
    {
        var id = run.ConversationId;
        // A settled predecessor can still be unwinding DriveAsync. Its removal
        // checks the run identity, so replacing it here cannot remove this reply.
        bool Register() =>
            (_runs.TryGetValue(id, out var previous) && previous.IsSettled && _runs.TryUpdate(id, run, previous))
            || _runs.TryAdd(id, run);

        if (ReplyStarted is not { } notify || !Register())
        {
            _ = DriveAsync(run, new CancellationToken(canceled: true), resume);
            return;
        }
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        run.Options.Mcp?.BeginReply(token);
        var completion = DriveAsync(run, token, resume);
        notify(new(id, run.Output.ReadAllAsync(), cts, completion));
    }

    private async Task DriveAsync(ExternalAgentRun run, CancellationToken ct, Func<CancellationToken, Task>? resume = null)
    {
        Exception? failure = null;
        try { await (resume is null ? _engine.RunAsync(run, ct) : resume(ct)).ConfigureAwait(false); }
        catch (Exception ex)
        {
            failure = ex;
            if (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                DiagnosticLog.WriteFailure("external", $"run agent={Agent} resume={run.Options.SessionId is not null} background={resume is not null}", ex);
        }
        _runs.TryRemove(new(run.ConversationId, run));
        run.Complete(failure);
    }

    /// <summary>Images go along as pictures; other files by path, which is how these
    /// agents read files anyway.</summary>
    private static AgentInput ToInput(ChatMessage? message, string? attachmentRoot)
    {
        var text = message?.AsText() ?? string.Empty;
        var attachments = message?.Attachments ?? [];
        var files = attachments
            .Where(a => a.IsWorkspaceFile && attachmentRoot is not null)
            .Select(a => Path.Combine(attachmentRoot!, a.WorkspaceRelativePath!))
            .ToArray();
        if (files.Length > 0) text = $"{text.TrimEnd()}\n\nAttached files:\n{string.Join('\n', files.Select(f => "- " + f))}".TrimStart();
        return new(text, attachments.Where(a => a is { IsImage: true, Bytes.Length: > 0 }).ToArray());
    }

    public bool CanEnqueue(string? conversationId) => Running(conversationId) is not null;

    public bool TryEnqueue(string? conversationId, string text, bool followUp, string? inputId = null)
    {
        if (Running(conversationId) is not { } run) return false;
        var input = new InjectedMessageDelta(text, inputId);
        if (followUp) return run.TryQueue(input);
        _engine.Steer(run, input);
        return true;
    }

    public async Task<QueueWithdrawal> TryWithdrawAsync(string? conversationId, string text, bool followUp, CancellationToken ct = default, string? inputId = null)
    {
        if (Running(conversationId) is not { } run) return QueueWithdrawal.TurnEnded;
        var input = new InjectedMessageDelta(text, inputId);
        var withdrawn = followUp ? run.TryUnqueue(input) : await _engine.WithdrawSteerAsync(run, input, ct).ConfigureAwait(false);
        return withdrawn ? QueueWithdrawal.Withdrawn : QueueWithdrawal.AlreadyTaken;
    }

    private ExternalAgentRun? Running(string? conversationId) =>
        conversationId is not null && _runs.TryGetValue(conversationId, out var run) && !run.IsSettled ? run : null;

    /// <summary>Bring a mode picked for the conversation into the turn it has running, if
    /// any, and mark the change in the reply. Approvals already waiting are let through
    /// by full access.</summary>
    public async Task ApplyModeAsync(string conversationId, ToolPermissionMode mode)
    {
        if (Running(conversationId) is not { } run) return;
        mode = Normalize(AgentDispatch.Limit(mode, run.Options.Ceiling));
        if (run.Mode == mode) return;
        bool applied;
        try { applied = await _engine.ApplyModeAsync(run, mode, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception) { applied = false; }
        run.Tool(new(Guid.NewGuid().ToString("N"), AgentTools.Mode, "info", ArgumentsJson: AgentTools.Args(
            ("mode", mode.ToString()), ("from", applied ? null : "next_turn"))));
    }

    // ---- sessions started elsewhere ------------------------------------------------------

    internal static DateTimeOffset OldestSession => DateTimeOffset.UtcNow.AddDays(-60);

    /// <summary>Sessions of the last 60 days in this folder that were started outside
    /// MolaGPT, newest first.</summary>
    /// <param name="exclude">Sessions a conversation here already continues.</param>
    public async Task<IReadOnlyList<ExternalAgentSession>> ListSessionsAsync(
        string folder, IReadOnlySet<string> exclude, CancellationToken ct)
    {
        var sessions = new List<ExternalAgentSession>();
        var seen = new HashSet<string>(exclude, StringComparer.Ordinal);
        await foreach (var session in _engine.ListSessionsAsync(folder, ct).ConfigureAwait(false))
        {
            if (!seen.Add(session.Id)) continue;
            sessions.Add(session);
            if (sessions.Count == 20) break;
        }
        return sessions;
    }

    public Task<IReadOnlyList<ExternalAgentHistoryMessage>> ReadSessionAsync(string folder, string sessionId, CancellationToken ct) =>
        _engine.ReadSessionAsync(folder, sessionId, ct);

    public Task StopBackgroundAsync(string conversationId, string taskId) =>
        _engine.StopBackgroundAsync(conversationId, taskId);

    public void SetBackgroundMode(bool background) => _engine.SetBackgroundMode(background);

    public ValueTask DisposeAsync() => _engine.DisposeAsync();
}
