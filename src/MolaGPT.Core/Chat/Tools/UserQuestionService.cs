namespace MolaGPT.Core.Chat.Tools;

public enum UserQuestionSubmitKind { Accepted, Invalid, Resolved }

public sealed record UserQuestionSubmitOutcome(
    UserQuestionSubmitKind Kind,
    string? Error,
    UserQuestionResolution? Resolution);

public sealed class UserQuestionPendingException(string message) : Exception(message);

/// <summary>Owns the single pending interactive question group of each conversation.
/// Desktop and remote submissions enter the same method; the first valid one or
/// the one deadline transition settles the group exactly once. The service knows
/// nothing about windows or phones, and only publishes immutable snapshots.</summary>
public sealed class UserQuestionService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Active> _active = new(StringComparer.Ordinal);
    private readonly Func<UserQuestionSettings> _settings;
    private readonly TimeProvider _time;

    private sealed class Active(
        UserQuestionService owner, PendingUserQuestionSet pending, string? turnId)
    {
        public UserQuestionService Owner { get; } = owner;
        public PendingUserQuestionSet Pending { get; } = pending;
        public string? TurnId { get; } = turnId;
        public TaskCompletionSource<UserQuestionResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ITimer? Timer { get; set; }
    }

    private sealed record ResolutionPlan(
        Active Active,
        UserQuestionResult? Result,
        UserQuestionResolution Resolution,
        long ServerNowMs);

    public UserQuestionService(Func<UserQuestionSettings> settings, TimeProvider? timeProvider = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The service clock, also used in remote serverNowMs so deadlines
    /// and clock readings never come from two different clocks.</summary>
    public long UtcNowMs => _time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Raised after the state transition, never while holding the lock.
    /// Subscribers are isolated: one failing notification cannot turn a completed
    /// answer into a failed tool call.</summary>
    public event Action<UserQuestionChange>? Changed;

    public PendingUserQuestionSet? GetPending(string? conversationId)
    {
        if (string.IsNullOrEmpty(conversationId)) return null;
        lock (_gate) return _active.TryGetValue(conversationId, out var active) ? active.Pending : null;
    }

    public int GetPendingCount(string? conversationId) => GetPending(conversationId) is null ? 0 : 1;

    public IReadOnlyList<PendingUserQuestionSet> Snapshot()
    {
        lock (_gate) return _active.Values.Select(active => active.Pending).ToList();
    }

    /// <summary>Publish a group and asynchronously wait for its result. The timeout
    /// policy and duration are read only here, at publish time. Cancellation removes
    /// the pending group as cancelled (never as a timeout delegation).</summary>
    public async Task<UserQuestionResult> AskAsync(
        string conversationId,
        string? turnId,
        IReadOnlyList<UserQuestion> questions,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        ArgumentNullException.ThrowIfNull(questions);
        if (questions.Count is < 1 or > 4) throw new ArgumentException("一组交互问题必须有 1–4 题。", nameof(questions));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var question in questions)
        {
            if (string.IsNullOrWhiteSpace(question.Id) || !ids.Add(question.Id))
                throw new ArgumentException("题目标识必须非空且在组内唯一。", nameof(questions));
            if (string.IsNullOrWhiteSpace(question.Question))
                throw new ArgumentException("题目不能为空。", nameof(questions));
            if (question.Options.Count == 0 && question.MultiSelect)
                throw new ArgumentException("纯文本题不能多选。", nameof(questions));
            if (question.Options.Select(o => o.Id).Distinct(StringComparer.Ordinal).Count() != question.Options.Count)
                throw new ArgumentException("选项标识在题内必须唯一。", nameof(questions));
        }
        ct.ThrowIfCancellationRequested();

        var settings = UserQuestionDefaults.Normalize(_settings());
        var timeoutSeconds = settings.TimeoutSeconds;
        var now = UtcNowMs;
        var pending = new PendingUserQuestionSet(
            conversationId, Guid.NewGuid().ToString("N"), now, checked(now + (long)timeoutSeconds * 1000),
            settings.TimeoutPolicy, questions.ToArray());
        var active = new Active(this, pending, turnId);
        lock (_gate)
        {
            if (_active.ContainsKey(conversationId))
                throw new UserQuestionPendingException("当前会话已有一组待回答问题，请等它处理完成或取消后再提问。");
            _active.Add(conversationId, active);
            try
            {
                var delay = TimeSpan.FromMilliseconds(Math.Max(0, pending.DeadlineAtMs - now));
                active.Timer = _time.CreateTimer(static state => ((Active)state!).Owner.OnDue((Active)state!), active, delay,
                    Timeout.InfiniteTimeSpan);
            }
            catch
            {
                _active.Remove(conversationId);
                throw;
            }
        }
        Raise(new UserQuestionChange(conversationId, pending, null, now));

        using var registration = ct.Register(static state => ((Active)state!).Owner.CancelActive((Active)state!), active);
        try
        {
            return await active.Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            CancelActive(active);
            throw;
        }
    }

    /// <summary>Submit raw answers from either client. Validation happens before
    /// any transition; invalid input returns a message and keeps the pending group.
    /// The caller cannot select the result source: it is Desktop or Phone here.
    /// The deadline is enforced here too, so a late timer callback cannot accept a
    /// submission that arrived after the fixed deadline.</summary>
    public UserQuestionSubmitOutcome Submit(
        string conversationId,
        string requestId,
        IReadOnlyList<UserQuestionAnswerInput> answers,
        UserQuestionSource source)
    {
        if (source == UserQuestionSource.Timeout) throw new ArgumentException("timeout is not a client source", nameof(source));
        if (string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(requestId))
            return new(UserQuestionSubmitKind.Resolved, "问题请求不存在或已处理。", null);
        ResolutionPlan? plan;
        lock (_gate)
        {
            if (!_active.TryGetValue(conversationId, out var active) || active.Pending.RequestId != requestId)
                return new(UserQuestionSubmitKind.Resolved, "问题请求不存在或已处理。", null);
            var now = UtcNowMs;
            if (now >= active.Pending.DeadlineAtMs)
            {
                plan = ResolveLocked(active, TimeoutResult(active.Pending), "timeout", "timeout", now);
            }
            else
            {
                if (!UserQuestionAnswerValidator.TryNormalize(active.Pending, answers, out var results, out var error))
                    return new(UserQuestionSubmitKind.Invalid, error ?? "答案格式无效。", null);
                var sourceText = UserQuestionWire.SourceText(source);
                plan = ResolveLocked(active, new UserQuestionResult(sourceText, results), "submitted", sourceText, now);
            }
        }
        Complete(plan);
        return plan.Resolution.Reason == "submitted"
            ? new(UserQuestionSubmitKind.Accepted, null, plan.Resolution)
            : new(UserQuestionSubmitKind.Resolved, "该组问题已超时。", plan.Resolution);
    }

    /// <summary>Cancels whichever group is active in the conversation. Used by
    /// lifecycle cleanup; the answer path uses a request-scoped cancellation.</summary>
    public bool CancelConversation(string conversationId, string? reason = null)
    {
        ResolutionPlan? plan = null;
        lock (_gate)
        {
            if (_active.TryGetValue(conversationId, out var active))
                plan = ResolveLocked(active, null, "cancelled", null, UtcNowMs);
        }
        if (plan is null) return false;
        Complete(plan);
        return true;
    }

    public bool CancelRequest(string conversationId, string requestId)
    {
        ResolutionPlan? plan = null;
        lock (_gate)
        {
            if (_active.TryGetValue(conversationId, out var active) && active.Pending.RequestId == requestId)
                plan = ResolveLocked(active, null, "cancelled", null, UtcNowMs);
        }
        if (plan is null) return false;
        Complete(plan);
        return true;
    }

    private void CancelActive(Active active)
    {
        ResolutionPlan? plan = null;
        lock (_gate)
        {
            if (_active.TryGetValue(active.Pending.ConversationId, out var current) && ReferenceEquals(current, active))
                plan = ResolveLocked(active, null, "cancelled", null, UtcNowMs);
        }
        if (plan is not null) Complete(plan);
    }

    private void OnDue(Active active)
    {
        ResolutionPlan? plan = null;
        lock (_gate)
        {
            if (!_active.TryGetValue(active.Pending.ConversationId, out var current) || !ReferenceEquals(current, active))
                return;
            var now = UtcNowMs;
            if (now < active.Pending.DeadlineAtMs)
            {
                // A timer implementation may wake a little early. Never shorten
                // the published wait; reschedule against the same fixed deadline.
                active.Timer?.Change(TimeSpan.FromMilliseconds(active.Pending.DeadlineAtMs - now), Timeout.InfiniteTimeSpan);
                return;
            }
            plan = ResolveLocked(active, TimeoutResult(active.Pending), "timeout", "timeout", now);
        }
        if (plan is not null) Complete(plan);
    }

    /// <summary>Caller holds _gate. Removing the reference is the single arbiter
    /// for submit, timeout and cancellation; the committed timer is disposed here
    /// and can no longer touch a later group because it checks the exact instance.</summary>
    private ResolutionPlan ResolveLocked(Active active, UserQuestionResult? result, string reason, string? source, long now)
    {
        _active.Remove(active.Pending.ConversationId);
        active.Timer?.Dispose();
        active.Timer = null;
        var resolution = new UserQuestionResolution(active.Pending.RequestId, reason, source, result);
        return new(active, result, resolution, now);
    }

    private void Complete(ResolutionPlan plan)
    {
        if (plan.Result is not null) plan.Active.Completion.TrySetResult(plan.Result);
        else plan.Active.Completion.TrySetCanceled();
        Raise(new UserQuestionChange(plan.Active.Pending.ConversationId, null, plan.Resolution, plan.ServerNowMs));
    }

    private void Raise(UserQuestionChange change)
    {
        if (Changed is not { } handlers) return;
        foreach (Action<UserQuestionChange> handler in handlers.GetInvocationList())
        {
            try { handler(change); }
            catch { /* A UI or remote listener must not fail the tool result. */ }
        }
    }

    private static UserQuestionResult TimeoutResult(PendingUserQuestionSet pending)
    {
        var status = pending.TimeoutPolicy == UserQuestionTimeoutPolicy.Skipped
            ? UserQuestionAnswerStatus.Skipped : UserQuestionAnswerStatus.Delegated;
        return new("timeout", pending.Questions.Select(question =>
            new UserQuestionAnswerResult(question.Id, status, [], [], null)).ToList());
    }
}
