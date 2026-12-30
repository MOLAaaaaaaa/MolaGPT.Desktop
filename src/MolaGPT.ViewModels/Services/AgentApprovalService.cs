using DiagnosticLog = MolaGPT.Desktop.Services.DiagnosticLog;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Tools;

namespace MolaGPT.ViewModels.Services;

/// <summary>
/// Approvals external agents are waiting for. The desktop card and a phone both answer
/// here, and the first answer counts. One conversation can have several waiting; they
/// are answered in the order they came.
/// </summary>
public sealed class AgentApprovalService(UserQuestionService questions) : IExternalAgentHost
{
    private sealed record Waiting(AgentApprovalRequest Request, TaskCompletionSource<AgentApprovalAnswer> Answer)
    {
        // External request IDs can come from the model. Correlate locally instead.
        public long LogId { get; } = Interlocked.Increment(ref _nextLogId);
    }

    private static long _nextLogId;

    private readonly object _gate = new();
    private readonly List<Waiting> _waiting = [];

    /// <summary>Raised on any thread with the conversation whose approvals changed.</summary>
    public event Action<string>? Changed;

    public IReadOnlyList<AgentApprovalRequest> Pending(string? conversationId)
    {
        lock (_gate) return _waiting.Where(w => w.Request.ConversationId == conversationId).Select(w => w.Request).ToArray();
    }

    /// <summary>False when the request was already answered or withdrawn.</summary>
    public bool Answer(string requestId, AgentApprovalAnswer answer)
    {
        Waiting? waiting;
        lock (_gate)
        {
            waiting = _waiting.Find(w => w.Request.Id == requestId);
            if (waiting is null || answer.Decision == AgentApprovalDecision.ApprovePlanAutoReview
                && !waiting.Request.AllowPlanAuto) return false;
            _waiting.Remove(waiting);
        }
        DiagnosticLog.Write("approval", $"answer id={waiting.LogId} decision={answer.Decision}");
        waiting.Answer.TrySetResult(answer);
        Changed?.Invoke(waiting.Request.ConversationId);
        return true;
    }

    public async Task<AgentApprovalAnswer> ApproveAsync(AgentApprovalRequest request, CancellationToken ct)
    {
        var waiting = new Waiting(request, new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            _waiting.Add(waiting);
            DiagnosticLog.Write("approval", $"pending id={waiting.LogId} kind={request.Kind}");
        }
        Changed?.Invoke(request.ConversationId);
        try { return await waiting.Answer.Task.WaitAsync(ct).ConfigureAwait(false); }
        finally
        {
            bool withdrawn;
            lock (_gate) withdrawn = _waiting.Remove(waiting);
            if (withdrawn)
            {
                DiagnosticLog.Write("approval", $"withdrawn id={waiting.LogId}");
                Changed?.Invoke(request.ConversationId);
            }
        }
    }

    public Task<UserQuestionResult> AskAsync(string conversationId, IReadOnlyList<UserQuestion> asked, CancellationToken ct) =>
        questions.AskAsync(conversationId, null, asked, ct);
}
