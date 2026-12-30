using System.Text.Json.Nodes;
using System.Threading.Channels;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>What the user sends into a turn.</summary>
internal sealed record AgentInput(string Text, IReadOnlyList<Attachment> Images);

/// <summary>
/// One reply being written: from the user's message until the agent has stopped and
/// nothing is queued. Engines push into it; the chat reads <see cref="Output"/>.
/// </summary>
internal sealed class ExternalAgentRun(
    string conversationId,
    string agentName,
    string modelId,
    string? effort,
    AgentInput input,
    ExternalAgentTurnOptions options,
    IExternalAgentHost host)
{
    private readonly Channel<ChatChunk> _output = Channel.CreateUnbounded<ChatChunk>(new() { SingleReader = true });
    private readonly Lock _gate = new();
    private readonly List<InjectedMessageDelta> _deferredSteers = [];
    private readonly List<InjectedMessageDelta> _followUps = [];
    private readonly SemaphoreSlim _asking = new(1, 1);
    private CancellationTokenSource _fullAccess = new();
    private ToolPermissionMode _mode = options.ApprovalMode;
    private bool _settled;
    private bool _wroteText;
    private bool _wroteThinking;

    // A CLI-initiated reply must not retain the preceding input and its images.
    public ExternalAgentRun NextReply(string? sessionId) =>
        new(conversationId, agentName, modelId, effort, new("", []),
            options with { SessionId = sessionId, PendingFork = null, ApprovalMode = Mode, PlanMode = PlanMode }, host);

    public string ConversationId => conversationId;
    public string AgentName => agentName;
    public string ModelId => modelId;
    public string? Effort => effort;
    public AgentInput Input => input;
    public ExternalAgentTurnOptions Options => options;
    public ChannelReader<ChatChunk> Output => _output.Reader;
    public bool PlanMode { get; set; } = options.PlanMode;
    public bool IsSettled { get { lock (_gate) return _settled; } }

    public ToolPermissionMode Mode
    {
        get { lock (_gate) return _mode; }
        set
        {
            CancellationTokenSource? granted = null;
            lock (_gate)
            {
                value = AgentDispatch.Limit(value, Options.Ceiling);
                if (_mode == value) return;
                if (value == ToolPermissionMode.FullAccess) granted = _fullAccess;
                else if (_mode == ToolPermissionMode.FullAccess) _fullAccess = new();
                _mode = value;
            }
            granted?.Cancel();
        }
    }

    // ---- output --------------------------------------------------------------------

    public void Emit(ChatChunk chunk) => _output.Writer.TryWrite(chunk);

    public void Text(string? delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        _wroteText = true;
        Emit(new ChatChunk(DeltaText: delta));
    }

    public void Thinking(string? delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        _wroteThinking = true;
        Emit(new ChatChunk(DeltaThinking: delta));
    }

    /// <summary>A new passage of text begins; keep it apart from the previous one.</summary>
    public void BreakText()
    {
        if (_wroteText) Emit(new ChatChunk(DeltaText: "\n\n"));
    }

    public void BreakThinking()
    {
        if (_wroteThinking) Emit(new ChatChunk(DeltaThinking: "\n\n"));
    }

    /// <summary>The user pressed stop: what the agent then reports as refused was cut off.</summary>
    public bool Stopping { get; set; }

    public void Tool(ToolCallDelta tool) =>
        Emit(new ChatChunk(Tool: Stopping && tool.Status == "declined" ? tool with { Status = "cancelled" } : tool));

    public void State(ExternalAgentStateDelta state) => Emit(new ChatChunk(AgentState: state));

    /// <summary>A message the user sent mid-run is being answered from here on.</summary>
    public void Injected(InjectedMessageDelta message)
    {
        _wroteText = _wroteThinking = false;
        Emit(new ChatChunk(Injected: message));
    }

    public void Complete(Exception? error)
    {
        lock (_gate) _settled = true;
        if (error is null) Emit(new ChatChunk(FinishReason: "stop"));
        _output.Writer.TryComplete(error);
    }

    // ---- queued messages -------------------------------------------------------------

    public bool TryQueue(InjectedMessageDelta message, bool steer = false)
    {
        lock (_gate)
        {
            if (_settled) return false;
            // A steer handed in while the CLI starts still precedes explicit follow-ups.
            (steer ? _deferredSteers : _followUps).Add(message);
            return true;
        }
    }

    public bool TryUnqueue(InjectedMessageDelta message)
    {
        lock (_gate) return _deferredSteers.Remove(message) || _followUps.Remove(message);
    }

    public InjectedMessageDelta? TakeDeferredSteer()
    {
        lock (_gate)
        {
            if (_deferredSteers.Count == 0) return null;
            var next = _deferredSteers[0];
            _deferredSteers.RemoveAt(0);
            return next;
        }
    }

    /// <summary>The next queued message; with none left the run takes no more.</summary>
    public InjectedMessageDelta? NextOrSettle()
    {
        lock (_gate)
        {
            var pending = _deferredSteers.Count > 0 ? _deferredSteers : _followUps;
            if (pending.Count == 0)
            {
                _settled = true;
                return null;
            }
            var next = pending[0];
            pending.RemoveAt(0);
            return next;
        }
    }

    // ---- waiting on a person -----------------------------------------------------------

    public async Task<AgentApprovalAnswer> ApproveAsync(AgentApprovalRequest request, CancellationToken ct)
    {
        CancellationToken granted;
        lock (_gate) granted = _fullAccess.Token;
        // Full access covers what the agent wants to do, not whether its plan is right.
        if (request.Kind == AgentApprovalKind.Plan)
            return await host.ApproveAsync(request with { AllowPlanAuto = request.AllowPlanAuto && Options.Ceiling != ToolPermissionMode.Approval }, ct)
                .ConfigureAwait(false);
        if (granted.IsCancellationRequested || Mode == ToolPermissionMode.FullAccess) return new(AgentApprovalDecision.AllowOnce);

        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, granted);
        try
        {
            return await host.ApproveAsync(request, either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (granted.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return new(AgentApprovalDecision.AllowOnce);
        }
    }

    /// <summary>Ask the user and show the exchange as a row. A subagent may ask while
    /// the main agent's question is still open; the second waits its turn.</summary>
    public async Task<UserQuestionResult> AskAsync(string rowId, IReadOnlyList<UserQuestion> questions, CancellationToken ct)
    {
        var arguments = QuestionArguments(questions);
        await _asking.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Tool(new(rowId, UserQuestionDefaults.ToolName, "running", ArgumentsJson: arguments));
            var result = await host.AskAsync(conversationId, questions, ct).ConfigureAwait(false);
            var saved = UserQuestionTool.SuccessJson(result);
            saved["agent"] = AgentName;
            Tool(new(rowId, UserQuestionDefaults.ToolName, "completed", ArgumentsJson: arguments,
                ResultPreviewJson: saved.ToJsonString(AgentTools.Json)));
            return result;
        }
        catch (OperationCanceledException)
        {
            Tool(new(rowId, UserQuestionDefaults.ToolName, "cancelled", ArgumentsJson: arguments));
            throw;
        }
        finally { _asking.Release(); }
    }

    internal static string QuestionArguments(IReadOnlyList<UserQuestion> questions) => new JsonObject
    {
        ["questions"] = new JsonArray(questions.Select(q =>
        {
            var node = new JsonObject { ["id"] = q.Id, ["question"] = q.Question, ["multiSelect"] = q.MultiSelect };
            if (q.Header is not null) node["header"] = q.Header;
            node["options"] = new JsonArray(q.Options.Select(o =>
            {
                var option = new JsonObject { ["id"] = o.Id, ["label"] = o.Label };
                if (o.Description is not null) option["description"] = o.Description;
                return (JsonNode)option;
            }).ToArray());
            return (JsonNode)node;
        }).ToArray())
    }.ToJsonString(AgentTools.Json);

    /// <summary>An answer in the words the agent reads.</summary>
    internal static IReadOnlyList<string> AnswerText(UserQuestionAnswerResult answer) => answer.Status switch
    {
        UserQuestionAnswerStatus.Skipped => ["The user skipped this question."],
        UserQuestionAnswerStatus.Delegated => ["The user leaves this decision to you."],
        _ => [.. answer.SelectedLabels, .. string.IsNullOrWhiteSpace(answer.Custom) ? Array.Empty<string>() : [answer.Custom.Trim()]]
    };
}
