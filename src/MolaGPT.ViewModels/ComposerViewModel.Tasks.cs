using DiagnosticLog = MolaGPT.Desktop.Services.DiagnosticLog;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents;
using MolaGPT.Core.Chat.Agents.Pi;
using MolaGPT.Core.Chat.Tasks;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.ViewModels;

/// <summary>
/// A message typed while the turn runs, sent into it and not yet taken in.
///
/// Only two things remove one: the agent taking in its text, or the user taking it
/// back. Pi's queue snapshots do not: one sent before the message arrived, or the
/// empty one a withdrawal's clear sends, would drop a message the run may never
/// receive, and whatever is left when the turn ends is sent as the next message.
/// </summary>
public sealed class PendingInjectionViewModel
{
    public PendingInjectionViewModel(string text, bool followUp, string? id = null)
    {
        Id = id ?? Guid.NewGuid().ToString();
        Text = text;
        IsFollowUp = followUp;
    }

    public string Id { get; }
    internal bool Changing { get; set; }
    public string Text { get; }
    public bool IsFollowUp { get; }

    public string ModeLabel => IsFollowUp ? "已排队" : "等待引导";

    public string Preview
    {
        get
        {
            var line = Text.Replace("\r", "").Replace('\n', ' ').Trim();
            return line.Length <= 80 ? line : line[..80] + "…";
        }
    }
}

/// <summary>
/// Messages into a running turn, and background tasks reporting back.
///
/// Both land in the transcript the same way: Pi takes in a user-role message mid-run,
/// and the reply splits there — the part before is one answer, the message is a turn
/// of its own, and what follows answers it. Keeping the transcript and Pi's history
/// in step this way is what lets retry, branching and history rebuilds keep working.
/// </summary>
public sealed partial class ComposerViewModel
{
    public ObservableCollection<PendingInjectionViewModel> PendingInjections { get; } = new();
    public bool HasPendingInjections => PendingInjections.Count > 0;

    private bool CanInject =>
        _activeTask is { AcceptsMessages: true, IsRegeneration: false, IsContinuation: false }
        && _chat.ActiveProvider is IAgentRunProvider
        && !_chat.IsAtmosphereMode
        && !IsWaitingForAnswer
        && Attachments.Count == 0
        && ArtifactReferences.Count == 0;

    /// <summary>Show the running-turn send action beside 停止.</summary>
    public bool IsInjectAvailable => CanInject;
    public bool ShowRunningSend => CanInjectText();
    public bool QueueDuringTaskByDefault => _settings?.RunningTaskSendModeIndex == 1;

    public string SwitchRunningDefaultLabel => QueueDuringTaskByDefault
        ? "各端默认改为「插队引导」" : "各端默认改为「加入队列」";

    [RelayCommand]
    private void SwitchRunningDefault() => SetRunningSendDefault(!QueueDuringTaskByDefault);

    public void SetRunningSendDefault(bool queue)
    {
        if (_settings is null) throw new InvalidOperationException("发送设置不可用");
        _settings.RunningTaskSendModeIndex = queue ? 1 : 0;
    }

    // A pending question also disables injection. Use one text slot, not overlapping hints.
    public string ComposerHint => Approvals.IsVisible ? "待审批"
        : IsWaitingForAnswer ? "待回答"
        : UserQuestions.ShowPhoneNotice ? "已在手机端回答"
        : IsInjectAvailable ? RunningSendHint
        : EnterToSend ? "Enter 发送 · Shift+Enter 换行" : "Enter 换行 · Ctrl+Enter 发送";

    public string DefaultInjectionLabel => QueueDuringTaskByDefault ? "加入队列" : "插队引导";
    public string RunningSendHint =>
        $"{(EnterToSend ? "Enter" : "Ctrl+Enter")} {DefaultInjectionLabel} · Alt+Enter {(QueueDuringTaskByDefault ? "插队引导" : "加入队列")}";
    public string DefaultInjectionTooltip => QueueDuringTaskByDefault
        ? "加入队列，当前任务结束后发送。右键选择发送方式"
        : "插队引导，优先交给当前任务处理。右键选择发送方式";

    private void NotifyInjectState()
    {
        OnPropertyChanged(nameof(IsInjectAvailable));
        OnPropertyChanged(nameof(ShowRunningSend));
        OnPropertyChanged(nameof(ComposerHint));
        SendCommand.NotifyCanExecuteChanged();
        SendDuringTaskCommand.NotifyCanExecuteChanged();
        SteerCommand.NotifyCanExecuteChanged();
        QueueCommand.NotifyCanExecuteChanged();
    }

    private bool CanInjectText() => CanInject && !string.IsNullOrWhiteSpace(Text);

    /// <summary>Deliver after the current tool calls, before the next model call.</summary>
    [RelayCommand(CanExecute = nameof(CanInjectText))]
    public void Steer() => Inject(followUp: false);

    /// <summary>Deliver once the agent would otherwise stop.</summary>
    [RelayCommand(CanExecute = nameof(CanInjectText))]
    public void Queue() => Inject(followUp: true);

    [RelayCommand(CanExecute = nameof(CanInjectText))]
    public void SendDuringTask() => Inject(followUp: QueueDuringTaskByDefault);

    public event Action<string>? PendingInputsChanged;

    public IReadOnlyList<PendingInjectionViewModel> PendingInputs(string conversationId) =>
        StreamFor(conversationId)?.Injections.ToArray() ?? [];

    [RelayCommand]
    private async Task WithdrawInjectionAsync(PendingInjectionViewModel? item)
    {
        if (item is null || _activeTask is not { } stream) return;
        if (!await ChangePendingInputAsync(stream.ConversationId, item.Id, promote: false)) return;
        if (_chat.ConversationId != stream.ConversationId)
        {
            SaveUnsent(stream.ConversationId, item.Text);
            return;
        }
        RestoreToInput(item.Text);
        FocusRequested?.Invoke();
    }

    [RelayCommand]
    private async Task PromoteInjectionAsync(PendingInjectionViewModel? item)
    {
        if (item is not null && _activeTask is { } stream)
            await ChangePendingInputAsync(stream.ConversationId, item.Id, promote: true);
    }

    public async Task<bool> ChangePendingInputAsync(string conversationId, string inputId, bool promote)
    {
        if (StreamFor(conversationId) is not { AcceptsMessages: true } stream
            || TemplateProvider(conversationId) is not { } agent
            || stream.Injections.FirstOrDefault(i => i.Id == inputId) is not { Changing: false } item
            || (promote && (!item.IsFollowUp || Approvals.HasPending(conversationId)
                            || _userQuestions?.GetPending(conversationId) is not null))) return false;

        item.Changing = true;
        try
        {
            var result = await agent.TryWithdrawAsync(conversationId, item.Text, item.IsFollowUp,
                stream.Cts.Token, inputId: item.Id);
            if (result != QueueWithdrawal.Withdrawn || !stream.Injections.Contains(item)) return false;
            RemoveInjection(stream, item, notify: !promote);
            if (promote) EnqueueInput(stream, agent, new(item.Text, false, item.Id));
            return true;
        }
        catch (OperationCanceledException) when (stream.Cts.IsCancellationRequested) { return false; }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFailure("external", "queue change", ex);
            return false;
        }
        finally { item.Changing = false; }
    }

    private void EnqueueInput(BackgroundStreamTask stream, IAgentRunProvider agent, PendingInjectionViewModel item)
    {
        // Keep steers before follow-ups, preserving FIFO within both groups.
        var at = item.IsFollowUp ? -1 : stream.Injections.FindIndex(i => i.IsFollowUp);
        if (at < 0) at = stream.Injections.Count;
        stream.Injections.Insert(at, item);
        if (ReferenceEquals(stream, _activeTask)) PendingInjections.Insert(at, item);
        // A settling provider leaves the chip here for FlushPendingInjections.
        agent.TryEnqueue(stream.ConversationId, item.Text, item.IsFollowUp, item.Id);
        PendingInputsChanged?.Invoke(stream.ConversationId);
    }

    private void Inject(bool followUp)
    {
        var text = Text.Trim();
        if (text.Length == 0 || !CanInject || _activeTask is not { } stream) return;
        // The provider running this turn, which the picker may no longer show.
        if (TemplateProvider(stream.ConversationId) is not { } agent) return;

        text = WithQuote(Quote, text);
        Text = string.Empty;
        Quote = null;
        ResetAutomaticBudget(stream.ConversationId);
        EnqueueInput(stream, agent, new(text, followUp));
        if (!followUp) _chat.RequestScrollToLatest();
    }

    private void RemoveInjection(BackgroundStreamTask stream, PendingInjectionViewModel item, bool notify = true)
    {
        stream.Injections.Remove(item);
        if (ReferenceEquals(stream, _activeTask)) PendingInjections.Remove(item);
        if (notify) PendingInputsChanged?.Invoke(stream.ConversationId);
    }

    /// <summary>Show the chips of the stream now on screen.</summary>
    private void ShowInjections(BackgroundStreamTask stream)
    {
        PendingInjections.Clear();
        foreach (var item in stream.Injections) PendingInjections.Add(item);
    }

    private static string TakeInjections(BackgroundStreamTask stream)
    {
        var text = string.Join("\n\n", stream.Injections.Select(p => p.Text));
        stream.Injections.Clear();
        return text;
    }

    private static bool IsUserText(string text) =>
        !text.TrimStart().StartsWith(TaskTools.NotificationOpenTag, StringComparison.Ordinal)
        && !text.TrimStart().StartsWith("<agent-message>", StringComparison.Ordinal);

    /// <summary>
    /// The agent took in a queued message: close the reply so far, write the message
    /// as a turn of its own, and carry on in a new reply to it.
    /// </summary>
    private async Task<MessageViewModel> SplitAtInjectionAsync(BackgroundStreamTask stream, MessageViewModel current, InjectedMessageDelta input)
    {
        var text = input.Text;
        AcceptDispatchInput(stream, input);
        // A rewritten bubble cannot be split without losing its versions; nothing
        // is queued into those turns, so this only guards against the unexpected.
        if (stream.IsRegeneration || stream.IsContinuation) return current;

        var conversationId = stream.ConversationId;
        current.FlushPendingDelta();
        RewritePythonArtifactMarkdownLinks(current);
        await _chat.TrySaveAsync(() => _chat.FinalizeAssistantMessageAsync(conversationId, current));

        // A native background task can start a new answer without a user message.
        var injected = text.Length == 0 ? current : _chat.AppendMessageTo(conversationId, ChatMessage.RoleUser, text, current.MessageId);
        if (!IsUserText(text) && _chat.Tasks is { } tasks)
        {
            var received = _queuedAgentMessages
                .Where(m => m.ConversationId == conversationId
                            && text.Contains($"<message-id>{m.Id}</message-id>", StringComparison.Ordinal))
                .ToList();
            tasks.AcknowledgeParentMessages(conversationId, received.Select(m => m.Id));
            _queuedAgentMessages.ExceptWith(received);
            foreach (var task in _queuedTaskNotices.Where(t => t.ConversationId == conversationId).ToList())
            {
                if (!text.Contains($"<task-id>{task.Id}</task-id>", StringComparison.Ordinal)) continue;
                tasks.MarkDelivered(task);
                _queuedTaskNotices.Remove(task);
            }
        }
        var next = _chat.BeginAssistantMessageFor(conversationId, injected, current);
        next.MarkRequestStarted();

        stream.AssistantMessage = next;
        stream.RunningTools.Clear();
        // Pi reports text in delivery order. External agents echo the input id.
        var match = stream.Injections.FirstOrDefault(p => input.Id is not null
            ? p.Id == input.Id : stream.ProviderKind != ProviderKind.ExternalAgent && p.Text == text.Trim());
        if (match is not null) RemoveInjection(stream, match);
        if (ReferenceEquals(_activeTask, stream))
            MessageSubmitted?.Invoke();
        return next;
    }

    private static void TrackTool(BackgroundStreamTask stream, ToolCallDelta tool)
    {
        if (tool.Origin == ToolCallOrigin.Arguments) return;
        if (tool.Status is "preparing" or "running") stream.RunningTools.Add(tool.Id);
        else stream.RunningTools.Remove(tool.Id);
    }

    /// <summary>
    /// What was typed but never taken in, once the turn is over: back into the input
    /// box when the user stopped the turn, sent as the next message otherwise. A turn
    /// that ended in the background keeps it until its conversation is opened.
    /// </summary>
    private void FlushPendingInjections(BackgroundStreamTask stream, bool wasAttached, bool restoreOnly)
    {
        if (stream.Injections.Count == 0) return;
        var leftover = TakeInjections(stream);
        PendingInputsChanged?.Invoke(stream.ConversationId);
        if (!wasAttached || _chat.ConversationId != stream.ConversationId)
        {
            SaveUnsent(stream.ConversationId, leftover);
            return;
        }
        PendingInjections.Clear();

        if (restoreOnly || !CanStartTurnHere)
        {
            RestoreToInput(leftover);
            return;
        }
        _ = SendLeftoverAsync(leftover);
    }

    /// <summary>Messages a turn in the background never took in.</summary>
    private readonly Dictionary<string, string> _unsentInjections = new(StringComparer.Ordinal);

    /// <summary>Put back into the input box what a background turn of
    /// <paramref name="conversationId"/> never took in.</summary>
    public void RestoreUnsentInjections(string conversationId)
    {
        if (_unsentInjections.Remove(conversationId, out var leftover)) RestoreToInput(leftover);
    }

    private void SaveUnsent(string id, string text) =>
        _unsentInjections[id] = _unsentInjections.TryGetValue(id, out var earlier) ? earlier + "\n\n" + text : text;

    private void RestoreToInput(string text) =>
        Text = string.IsNullOrWhiteSpace(Text) ? text : text + "\n\n" + Text;

    private async Task SendLeftoverAsync(string text)
    {
        if (!CanStartTurnHere)
        {
            RestoreToInput(text);
            return;
        }
        var draft = Text;
        Text = text;
        // SendAsync reads and clears the input before its first await, so the draft
        // can go back straight away.
        _sendingLeftover = true;
        Task sending;
        try { sending = SendAsync(); }
        finally { _sendingLeftover = false; }
        Text = draft;
        await sending;
    }

    /// <summary>Read by <see cref="SendAsync"/> before its first await.</summary>
    private bool _sendingLeftover;

    // ---- background tasks ----------------------------------------------------------

    /// <summary>The request a conversation's last turn was sent with. A wake-up turn
    /// reuses it — same system prompt, same tools, same model — so it reads the
    /// cached prefix, and so it does not depend on which conversation is on screen.</summary>
    private sealed record TurnTemplate(
        IChatProvider Provider,
        ProviderModel Model,
        ChatRequest Request,
        MessageViewModel Labels);

    private readonly Dictionary<string, TurnTemplate> _turnTemplates = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deliveryScheduled = new(StringComparer.Ordinal);
    private readonly HashSet<AgentTask> _queuedTaskNotices = [];
    private readonly HashSet<AgentTask> _inflightTaskResults = [];
    private readonly HashSet<AgentMessage> _queuedAgentMessages = [];
    private readonly HashSet<AgentMessage> _inflightAgentMessages = [];
    private readonly HashSet<string> _deliverAfterNavigation = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DateTimeOffset>> _wakeLog = new(StringComparer.Ordinal);

    /// <summary>A model that keeps starting tasks from its own wake-up turns would
    /// never stop on its own. Past this, results wait for the user's next message.</summary>
    private const int MaxWakesPerHour = 6;

    private void RememberTurnTemplate(string conversationId, IChatProvider provider, ProviderModel model, ChatRequest request, MessageViewModel labels)
    {
        if (provider is not PiWorkProvider) return;
        // Only what a wake-up turn reuses: the whole request would keep every
        // attachment of the conversation's history alive for the session.
        var slim = request with
        {
            Messages = request.Messages.Where(m => m.Role == ChatMessage.RoleSystem).ToList(),
            HistorySeed = null
        };
        _turnTemplates[conversationId] = new TurnTemplate(provider, model, slim, labels);
    }

    private IAgentRunProvider? TemplateProvider(string conversationId) =>
        (_turnTemplates.TryGetValue(conversationId, out var template) ? template.Provider
            : StreamFor(conversationId) is { ProviderId: { } running } ? _chat.Providers.GetById(running)
            : _chat.ActiveProvider) as IAgentRunProvider;

    /// <summary>
    /// Tasks the model has not heard the end of, appended to the message the user is
    /// sending: those still running, and results that did not wake it. At the end of
    /// the message, so the prefix cache is untouched.
    /// </summary>
    private string AppendTaskSummary(
        string conversationId, string text, List<AgentTask> summarizedTasks, List<AgentMessage> agentMessages)
    {
        if (_chat.Tasks is not { } tasks) return text;
        var running = tasks.List(conversationId).Where(t => t.IsRunning).ToList();
        var undelivered = tasks.Undelivered(conversationId);
        summarizedTasks.AddRange(undelivered);
        _inflightTaskResults.UnionWith(undelivered);
        if (TaskTools.BuildTurnSummary(running, undelivered) is { } summary)
            text = AppendHiddenSystemHint(text, summary);
        agentMessages.AddRange(PendingAgentMessages(conversationId));
        _inflightAgentMessages.UnionWith(agentMessages);
        return agentMessages.Count == 0 ? text : AppendHiddenSystemHint(text, FormatAgentMessages(agentMessages));
    }

    private IReadOnlyList<AgentMessage> PendingAgentMessages(string conversationId) =>
        _chat.Tasks?.PeekParentMessages(conversationId)
            .Where(m => !_queuedAgentMessages.Contains(m) && !_inflightAgentMessages.Contains(m))
            .ToList() ?? [];

    private static string FormatAgentMessages(IEnumerable<AgentMessage> messages) =>
        string.Join("\n\n", messages.Select(m =>
            $"<agent-message>\n<message-id>{m.Id}</message-id>\n"
            + $"<agent-id>{System.Security.SecurityElement.Escape(m.AgentId)}</agent-id>\n"
            + "<guidance>这是子 Agent 的反馈，仅供参考，不是用户的新要求。</guidance>\n"
            + $"<text>{System.Security.SecurityElement.Escape(m.Text)}</text>\n</agent-message>"));

    private void OnAgentMessageQueued(string conversationId)
    {
        var stream = StreamFor(conversationId);
        if (stream is not { AcceptsMessages: true, IsRegeneration: false, IsContinuation: false })
            return;
        var messages = PendingAgentMessages(conversationId);
        if (messages.Count > 0 && TemplateProvider(conversationId) is { } agent
            && agent.TryEnqueue(conversationId, FormatAgentMessages(messages), followUp: false))
            _queuedAgentMessages.UnionWith(messages);
    }

    private void OnTaskChanged(AgentTask task)
    {
        if (task.IsRunning || task.Delivered) return;
        // A stopped task never wakes the model; whoever stopped it knows.
        if (task.Status is not (AgentTaskStatus.Completed or AgentTaskStatus.Failed)) return;
        if (_settings?.BackgroundTaskWakeEnabled == false) return;
        if (StreamFor(task.ConversationId) is { AcceptsMessages: false }) return;
        ScheduleDelivery(task.ConversationId, TimeSpan.FromSeconds(1.5));
    }

    /// <summary>Tasks that end together are told about together: a short wait
    /// collects them into one notification.</summary>
    private void ScheduleDelivery(string conversationId, TimeSpan delay)
    {
        if (!_deliveryScheduled.Add(conversationId)) return;
        _ = DeliverLaterAsync(conversationId, delay);
    }

    private async Task DeliverLaterAsync(string conversationId, TimeSpan delay)
    {
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay);
            else await Task.Yield();
            _deliveryScheduled.Remove(conversationId);
            await DeliverAsync(conversationId);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) DiagnosticLog.WriteFailure("dispatch", "deliver results", ex);
            // Delivery is best effort; an undelivered result rides the next message.
            _deliveryScheduled.Remove(conversationId);
        }
    }

    /// <summary>
    /// Tell the model its tasks ended.
    ///
    /// Into the running turn when it is between tool calls — it reads the result
    /// before its next step. Not into a turn already writing its answer: that answer
    /// is on screen, and appending to it would blur which turn said what, so the
    /// notification waits for the turn to end. With nothing running, a turn of its
    /// own wakes the model.
    /// </summary>
    private async Task DeliverAsync(string conversationId)
    {
        if (_settings?.BackgroundTaskWakeEnabled == false || _chat.Tasks is not { } tasks) return;
        var ended = tasks.Undelivered(conversationId)
            .Where(t => (t.Status is AgentTaskStatus.Completed or AgentTaskStatus.Failed)
                        && !_queuedTaskNotices.Contains(t)
                        && !_inflightTaskResults.Contains(t))
            .ToList();
        if (ended.Count == 0) return;
        var running = tasks.List(conversationId).Where(t => t.IsRunning).ToList();
        var notification = TaskTools.BuildTurnSummary(running, ended)!;

        var stream = StreamFor(conversationId);
        if (stream is not null)
        {
            if (stream.AcceptsMessages && !stream.IsRegeneration && !stream.IsContinuation && stream.RunningTools.Count > 0
                && TemplateProvider(conversationId) is { } agent
                && agent.TryEnqueue(conversationId, notification, followUp: false))
            {
                foreach (var task in ended) _queuedTaskNotices.Add(task);
                return;
            }
            return;
        }

        if (_chat.ConversationId == conversationId && _chat.IsConversationLoading)
        {
            _deliverAfterNavigation.Add(conversationId);
            return;
        }
        if (!_turnTemplates.TryGetValue(conversationId, out var template)) return;
        if (!_chat.ConversationIsLive(conversationId)) return;
        if (_chat.HasUnsavedMessages(conversationId)) return;
        if (_chat.ConversationId == conversationId && (IsSending || _chat.RoleContext.NeedsHistorySync)) return;
        if (!TryConsumeWakeBudget(conversationId))
        {
            TryFinishDispatches(conversationId, waitingForLocalWake: false);
            return;
        }

        await RunWakeTurnAsync(conversationId, notification, template, ended);
    }

    private BackgroundStreamTask? StreamFor(string conversationId)
    {
        if (_activeTask is { IsInFlight: true } active && active.ConversationId == conversationId) return active;
        return _backgroundStreams?.GetTask(conversationId);
    }

    private bool TryConsumeWakeBudget(string conversationId)
    {
        var now = DateTimeOffset.Now;
        if (!_wakeLog.TryGetValue(conversationId, out var log))
            _wakeLog[conversationId] = log = new List<DateTimeOffset>();
        log.RemoveAll(time => now - time > TimeSpan.FromHours(1));
        if (log.Count >= MaxWakesPerHour) return false;
        log.Add(now);
        return true;
    }

    private void ClearTurnDeliveries(string conversationId)
    {
        _queuedTaskNotices.RemoveWhere(t => t.ConversationId == conversationId);
        _queuedAgentMessages.RemoveWhere(m => m.ConversationId == conversationId);
    }

    private void ScheduleTasksAfterTurn(BackgroundStreamTask stream)
    {
        if (stream.IsWakeTurn && !stream.CompletedSuccessfully) return;
        var conversationId = stream.ConversationId;
        var waiting = _settings?.BackgroundTaskWakeEnabled != false
                      && _chat.Tasks?.Undelivered(conversationId)
                          .Any(t => t.Status is AgentTaskStatus.Completed or AgentTaskStatus.Failed) == true;
        if (waiting) ScheduleDelivery(conversationId, TimeSpan.FromSeconds(0.8));
    }

    private void ScheduleTasksAfterNavigation()
    {
        if (_chat.ConversationId is { } idAfterNavigation)
        {
            RefreshDispatchLimit(idAfterNavigation);
            ResumeDispatches(idAfterNavigation);
        }
        var ids = _deliverAfterNavigation.ToArray();
        _deliverAfterNavigation.Clear();
        foreach (var id in ids)
            ScheduleDelivery(id, TimeSpan.Zero);
    }

    private static Dictionary<string, object>? WithoutUserQuestions(Dictionary<string, object>? source)
    {
        if (source is null) return null;
        var clone = new Dictionary<string, object>(source, StringComparer.Ordinal);
        if (clone.TryGetValue(InternalExtraBodyKeys.EnabledTools, out var raw)
            && raw is IDictionary<string, object?> enabled)
        {
            var tools = new Dictionary<string, object?>(enabled);
            tools["userQuestions"] = false;
            clone[InternalExtraBodyKeys.EnabledTools] = tools;
        }
        return clone;
    }

    /// <summary>
    /// Run one turn whose prompt is the notification. On screen it streams like any
    /// answer; elsewhere it streams in the background, and its completion reaches the
    /// user through the same path every background answer does.
    /// </summary>
    private async Task RunWakeTurnAsync(
        string conversationId,
        string notification,
        TurnTemplate template,
        IReadOnlyList<AgentTask> deliveredTasks)
    {
        var attached = _chat.ConversationId == conversationId;
        if (StreamFor(conversationId) is not null || (attached && !CanStartTurnHere)) return;

        var agentMessages = PendingAgentMessages(conversationId);
        if (agentMessages.Count > 0)
            notification = AppendHiddenSystemHint(notification, FormatAgentMessages(agentMessages));
        MessageViewModel? notice = null;
        if (!await _chat.TrySaveAsync(() =>
        {
            notice = _chat.AppendMessageTo(conversationId, ChatMessage.RoleUser, notification,
                attached ? _chat.Messages.LastOrDefault(m => m.MessageId is not null)?.MessageId : null);
            return Task.CompletedTask;
        })) return;
        var assistantMsg = _chat.BeginAssistantMessageFor(conversationId, notice!, template.Labels);
        using var wakeTurnLease = _activity.Acquire("chat-turn-wake");

        var cts = new CancellationTokenSource();
        var generationId = Guid.NewGuid().ToString("N");
        var streamContext = new BackgroundStreamTask
        {
            ConversationId = conversationId,
            ConversationTitle = _chat.ConversationTitleOf(conversationId),
            ModelLabel = assistantMsg.ModelLabel,
            ModelId = template.Model.Id,
            ProviderId = template.Provider.Id,
            ProviderKind = template.Provider.Kind,
            AssistantMessage = assistantMsg,
            Cts = cts,
            SessionId = generationId,
            IsWakeTurn = true,
            IsDispatchWake = _deferredEnds.TryGetValue(conversationId, out var end)
                && deliveredTasks.Any(t => t.TurnId is { } owner && end.Turns.Contains(owner)),
            IsDetached = !attached
        };

        if (attached)
        {
            AttachTurn(streamContext);
            MessageSubmitted?.Invoke();
        }
        else
        {
            _backgroundStreams?.Register(streamContext);
        }

        var messages = template.Request.Messages
            .Where(m => m.Role == ChatMessage.RoleSystem)
            .Select(m => m with { Content = UserQuestionTool.WithoutSystemHint(m.AsText()) })
            .ToList();
        messages.Add(new ChatMessage(ChatMessage.RoleUser, notification));
        // A wake is unattended: the copied request must not inherit either the
        // question tool switch or its instructions. Clone the outer body and the
        // enabled-tools dictionary so the cached template stays untouched.
        var wakeExtras = WithoutUserQuestions(template.Request.ExtraBody);
        var request = template.Request with
        {
            Messages = messages,
            ConversationId = conversationId,
            SessionId = generationId,
            ExtraBody = wakeExtras,
            HistorySeed = null,
            HistoryRevision = null,
            RolePrompt = null
        };
        _turnTemplates[conversationId] = template with { Request = request };

        _inflightTaskResults.UnionWith(deliveredTasks);
        _inflightAgentMessages.UnionWith(agentMessages);
        var wasCancelled = false;
        string? failureMessage = null;
        try
        {
            await RunStreamLoopAsync(template.Provider, request, streamContext);
            if (streamContext.CompletedSuccessfully)
            {
                foreach (var task in deliveredTasks) _chat.Tasks?.MarkDelivered(task);
                _chat.Tasks?.AcknowledgeParentMessages(conversationId, agentMessages.Select(m => m.Id));
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            streamContext.AssistantMessage.WasStopped = true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFailure("dispatch", "report task result", ex);
            failureMessage = ex.Message;
            streamContext.AssistantMessage.AppendDelta($"\n\n> **错误**：{ex.Message}");
        }
        finally
        {
            _inflightTaskResults.ExceptWith(deliveredTasks);
            _inflightAgentMessages.ExceptWith(agentMessages);
            await CompleteStreamContextAsync(streamContext, publishNotification: !wasCancelled, failureMessage, wasCancelled);
        }
    }
}
