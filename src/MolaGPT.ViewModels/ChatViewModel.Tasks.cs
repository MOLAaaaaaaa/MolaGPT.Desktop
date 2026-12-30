using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Agents.Pi;
using MolaGPT.Core.Chat.Tasks;
using MolaGPT.Core.Chat.Tools.PythonExecution;
using MolaGPT.Core.Models;
using MolaGPT.Storage;
using MolaGPT.Storage.Repositories;

namespace MolaGPT.ViewModels;

public sealed record ExternalThread(ExternalAgentProvider Provider, string SessionId, string Folder)
{
    public string Batch => ExternalAgents.Info(Provider.Agent).Key + ":" + SessionId;
}

/// <summary>A running background task of the conversation on screen.</summary>
public sealed partial class TaskChipViewModel : ObservableObject
{
    private readonly AgentTask _task;
    private readonly Action<string> _stop;
    private readonly Action<string>? _inspect;

    public TaskChipViewModel(AgentTask task, Action<string> stop, Action<string>? inspect)
    {
        _task = task;
        _stop = stop;
        _inspect = inspect;
    }

    public string Id => _task.Id;
    public string Label => _task.Label;
    public string KindLabel => _task.Kind == AgentTaskKinds.Agent ? "子代理" : "Python";
    public bool CanInspect => _task.AgentId is not null;
    public string ElapsedText => TaskTools.FormatElapsed(_task.Elapsed);

    public void Tick() => OnPropertyChanged(nameof(ElapsedText));

    [RelayCommand]
    private void Stop() => _stop(_task.Id);

    [RelayCommand]
    private void Inspect()
    {
        if (_task.AgentId is { } agentId) _inspect?.Invoke(agentId);
    }
}

/// <summary>A conversation branched off into one of its own.</summary>
/// <param name="Draft">The text of the user message the branch was taken at, for
/// the input box — the branch ends just before it.</param>
public sealed record ConversationBranch(string Id, string Title, string? ProviderId, string? PersonaLabel, string? Draft);

public sealed partial class ChatViewModel
{
    private AgentTaskRegistry? _tasks;
    private Action<Action>? _post;
    private Timer? _taskClock;
    private readonly Dictionary<string, string> _storedTaskStates = new(StringComparer.Ordinal);

    public AgentTaskRegistry? Tasks => _tasks;

    /// <summary>The conversation's tasks that are still running — state, drawn as a
    /// chip in the composer, not announced.</summary>
    public ObservableCollection<TaskChipViewModel> ConversationTasks { get; } = new();
    public ObservableCollection<SubagentViewModel> Subagents { get; } = new();

    public int RunningTaskCount => ConversationTasks.Count;
    public bool HasRunningTasks => ConversationTasks.Count > 0;
    public bool ShowSubagentCount => SubagentCount > 0;
    public int SubagentCount => Subagents.Count + _collaborators;
    public bool HasMultipleSubagents => Subagents.Count > 1;
    public bool HasNativeSubagents => Subagents.Count > 0;
    public bool HasSubagents => HasNativeSubagents || HasDispatches;
    [ObservableProperty] private bool _hasRunningSubagents;

    /// <summary>Every task change in every conversation, on the UI thread.</summary>
    public event Action<AgentTask>? TaskChanged;

    public event Action<string>? AgentMessageQueued;
    public event Action<string?>? SubagentInspectRequested;

    /// <param name="post">Runs an action on the UI thread. The registry raises its
    /// events wherever a task happened to end.</param>
    public void AttachTaskRegistry(AgentTaskRegistry registry, Action<Action> post)
    {
        _tasks = registry;
        _post = post;
        registry.Changed += task => post(() => _ = OnTaskChangedAsync(task));
        registry.AgentActivityChanged += (conversationId, agentId, activity) => post(() =>
        {
            if (conversationId != ConversationId) return;
            var agent = Subagents.FirstOrDefault(item => item.Id == agentId);
            if (agent is null)
            {
                RefreshSubagents();
                agent = Subagents.FirstOrDefault(item => item.Id == agentId);
            }
            agent?.ApplyActivity(activity);
            agent?.RefreshProgress();
        });
        registry.ParentMessageQueued += conversationId => post(() => AgentMessageQueued?.Invoke(conversationId));
        ConversationTasks.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(RunningTaskCount));
            OnPropertyChanged(nameof(HasRunningTasks));
        };
        Subagents.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(SubagentCount));
            OnPropertyChanged(nameof(ShowSubagentCount));
            OnPropertyChanged(nameof(HasMultipleSubagents));
            OnPropertyChanged(nameof(HasSubagents));
            OnPropertyChanged(nameof(HasNativeSubagents));
        };
    }

    private async Task OnTaskChangedAsync(AgentTask task)
    {
        if (!task.IsRunning && _messageRepo is not null)
        {
            var conversationId = task.ConversationId;
            var taskId = task.Id;
            var state = TaskTools.StatusName(task.Status);
            await TrySaveAsync(() => QueueMessageWrite(task.ConversationId, () => _messageRepo.UpdateBackgroundTaskState(
                conversationId, taskId, state)));
        }
        if (task.ConversationId == ConversationId)
        {
            RefreshConversationTasks();
            if (!task.IsRunning && task.Kind is AgentTaskKinds.Agent or AgentTaskKinds.Python)
                RefreshArtifacts(autoOpenNewFiles: true);
        }
        TaskChanged?.Invoke(task);
    }

    /// <summary>Rebuild the running-task chip for the conversation on screen and bring
    /// its tool cards in line with the registry.</summary>
    public void RefreshConversationTasks()
    {
        ConversationTasks.Clear();
        RefreshSubagents();
        RefreshServerSubagents();
        if (_tasks is not null && !string.IsNullOrEmpty(ConversationId))
        {
            foreach (var task in _tasks.List(ConversationId!).Where(t => t.IsRunning))
                ConversationTasks.Add(new TaskChipViewModel(task, StopTask, id => SubagentInspectRequested?.Invoke(id)));
        }
        ApplyTaskStates();
        UpdateTaskClock();
    }

    private void RefreshSubagents()
    {
        var agents = _tasks is not null && !string.IsNullOrEmpty(ConversationId)
            ? _tasks.ListAgents(ConversationId!) : [];
        foreach (var item in Subagents.Where(item => !item.IsServer && agents.All(agent => agent.Id != item.Id)).ToArray())
        {
            item.Dispose();
            Subagents.Remove(item);
        }
        foreach (var agent in agents)
        {
            var item = Subagents.FirstOrDefault(existing => existing.Id == agent.Id);
            if (item is null)
            {
                item = new SubagentViewModel(agent, StopTask);
                item.UpdateTask(agent.LatestTaskId is { } newTaskId
                    ? _tasks!.Find(ConversationId!, newTaskId) : null);
                foreach (var activity in _tasks!.ListAgentActivities(ConversationId!, agent.Id))
                    item.ApplyActivity(activity);
                Subagents.Add(item);
            }
            else
                item.UpdateTask(agent.LatestTaskId is { } taskId ? _tasks!.Find(ConversationId!, taskId) : null);
        }
    }

    internal void ResolveChild(string conversation, string messageId, string batch, string child, string status)
    {
        if (_messageRepo is null) return;
        _messageRepo.ResolveChild(conversation, messageId, batch, child, status);
        if (conversation != ConversationId) return;
        var frame = Messages.FirstOrDefault(m => m.MessageId == messageId)?.ServerSubagents
            ?? _pendingOlderMessages.FirstOrDefault(m => m.Id == messageId)?.Subagents;
        if (MessageRepository.ResolveChildStatus(frame, batch, child, status)) RefreshServerSubagents();
    }

    private IReadOnlyList<JsonObject> _externalChildren = [];

    public ExternalThread? GetExternalThread(string conversationId)
    {
        if (!IsConversationLoading && ConversationId == conversationId && ActiveProvider is ExternalAgentProvider active
            && RoleContext.Agent?.SessionId is { } session)
            return new(active, session, WorkDirectory ?? ActiveProject?.Path ?? PythonExecutionTool.GetSessionDirectory(conversationId));
        if (ReadStoredConversation(conversationId) is not { Provider: ExternalAgentProvider provider } stored
            || stored.RoleContext.Agent?.SessionId is not { } parent) return null;
        return new(provider, parent, stored.Row.WorkDir ?? Projects?.Find(stored.Row.ProjectId)?.Path ?? PythonExecutionTool.GetSessionDirectory(conversationId));
    }

    private async Task RestoreExternalChildrenAsync(ExternalThread thread, CancellationToken ct)
    {
        try
        {
            var children = await thread.Provider.ListChildrenAsync(thread.SessionId, thread.Folder, ct);
            if (ct.IsCancellationRequested || RoleContext.Agent?.SessionId != thread.SessionId) return;
            _externalChildren = children;
            RefreshServerSubagents();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is ExternalAgentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            PerfTrace?.Invoke("agent.children", ex.Message);
        }
    }

    internal void InspectExternalChild(SubagentViewModel item)
    {
        if (item.ExternalChildId is { } child && ConversationId is { } id && GetExternalThread(id) is { } thread
            && item.Id == $"server:{thread.Batch}:{child}")
            _ = item.ReadExternalAsync(thread, child, NavigationToken);
    }

    private readonly Dictionary<string, SubagentViewModel> _dispatchCards = [];

    private int _collaborators;
    public int AttentionCount { get; private set; }
    public string CollaborationTitle => AttentionCount > 0 ? $"协作 · {AttentionCount} 需关注" : "协作任务";
    public string? InspectedDispatch { get; private set; }
    public bool InspectingDispatch => InspectedDispatch is not null;
    public void InspectDispatch(string? task)
    {
        InspectedDispatch = task;
        OnPropertyChanged(nameof(InspectingDispatch));
        LoadDispatchPage();
    }
    private readonly Stack<long> _dispatchPages = [];
    private long _nextDispatchCursor;
    public bool HasDispatches { get; private set; }
    public IReadOnlyList<DispatchCard> DispatchRows { get; private set; } = [];
    public bool MoreDispatches { get; private set; }
    public bool PreviousDispatches => !InspectingDispatch && _dispatchPages.Count > 0;
    public bool EmptyDispatches => DispatchRows.Count == 0;
    public bool CanTidy => DispatchFilter == 2 && (MoreDispatches || PreviousDispatches
        ? DispatchRows.Any(t => t.CanArchive) : DispatchRows.Count(t => t.CanArchive) > 1);
    [ObservableProperty] private int _dispatchFilter;
    public string AttentionLabel => AttentionCount == 0 ? "需关注" : $"需关注 {AttentionCount}";
    public bool ActiveTab => DispatchFilter == 0;
    public bool AttentionTab => DispatchFilter == 1;
    public bool HistoryTab => DispatchFilter == 2;
    public bool ArchiveTab => DispatchFilter == 3;
    public bool ShowGroupNote => ActiveTab && !InspectingDispatch && DispatchRows.Any(t => t.Grouped);

    partial void OnDispatchFilterChanged(int value)
    {
        _dispatchPages.Clear();
        foreach (var name in new[] { nameof(ActiveTab), nameof(AttentionTab), nameof(HistoryTab), nameof(ArchiveTab) })
            OnPropertyChanged(name);
        LoadDispatchPage();
    }

    [RelayCommand]
    private void DispatchPage(string? direction)
    {
        if (direction == "next" && MoreDispatches) _dispatchPages.Push(_nextDispatchCursor);
        else if (direction == "previous" && PreviousDispatches) _dispatchPages.Pop();
        LoadDispatchPage();
    }

    private bool DispatchVisible(string? providerId) =>
        AccountProvidersAllowed || !MolaGptProviderIds.IsMolaGptAccount(providerId);

    private void LoadDispatchPage()
    {
        var filter = DispatchFilter switch { 1 => "attention", 2 => "history", 3 => "archive", _ => "active" };
        if (InspectedDispatch is { } key && ConversationId is { } parent)
        {
            var card = _conversationRepo?.DispatchCards(parent, "references", ids: [key]).SingleOrDefault();
            if (card is not null && (AccountProvidersAllowed || !MolaGptProviderIds.IsMolaGptAccount(card.ProviderId)))
            {
                DispatchRows = [card with { IsDetail = true }];
                MoreDispatches = false;
                OnPropertyChanged(nameof(DispatchRows));
                OnPropertyChanged(nameof(ShowGroupNote));
                OnPropertyChanged(nameof(EmptyDispatches));
                OnPropertyChanged(nameof(MoreDispatches));
                OnPropertyChanged(nameof(PreviousDispatches));
                return;
            }
            InspectedDispatch = null;
            OnPropertyChanged(nameof(InspectingDispatch));
        }
        IReadOnlyList<DispatchCard> page;
        while (true)
        {
            page = ConversationId is { } id ? _conversationRepo?.DispatchCards(id, filter,
                _dispatchPages.TryPeek(out var before) ? before : long.MaxValue, allowed: DispatchVisible) ?? [] : [];
            if (page.Count > 0 || !_dispatchPages.TryPop(out _)) break;
        }
        MoreDispatches = filter != "active" && page.Count > 32;
        if (MoreDispatches) _nextDispatchCursor = page[31].Cursor;
        DispatchRows = MoreDispatches ? page.Take(32).ToArray() : page;
        foreach (var property in new[] { nameof(DispatchRows), nameof(MoreDispatches), nameof(PreviousDispatches), nameof(EmptyDispatches), nameof(ShowGroupNote), nameof(CanTidy) })
            OnPropertyChanged(property);
    }

    internal void RefreshDispatchCards(bool reset = false)
    {
        if (reset)
        {
            _dispatchPages.Clear();
            InspectedDispatch = null;
            OnPropertyChanged(nameof(InspectingDispatch));
            DispatchFilter = 0;
        }
        var id = ConversationId;
        var tasks = id is null ? [] : _conversationRepo?.DispatchCards(id, allowed: DispatchVisible) ?? [];
        var wasAvailable = HasDispatches;
        var summary = id is null ? default : _conversationRepo?.DispatchSummary(id, DispatchVisible) ?? default;
        AttentionCount = summary.AttentionCount;
        OnPropertyChanged(nameof(AttentionCount));
        OnPropertyChanged(nameof(AttentionLabel));
        OnPropertyChanged(nameof(CollaborationTitle));
        HasDispatches = summary.Available;
        if (AttentionCount > 0 && (!wasAvailable || reset)) DispatchFilter = 1;
        else if (HasDispatches && (!wasAvailable || reset) && tasks.All(t => !t.IsActive && !t.CanRetry && t.Report is not ("pending" or "sending")))
            DispatchFilter = tasks.Count == 0 ? 3 : 2;
        _collaborators = tasks.Where(t => t.IsActive || t.CanRetry || t.Report is "pending" or "sending")
            .Select(t => t.ChildId).Distinct().Count();
        foreach (var property in new[] { nameof(HasDispatches), nameof(SubagentCount), nameof(ShowSubagentCount), nameof(HasSubagents) })
            OnPropertyChanged(property);
        if (HasDispatches || DispatchRows.Count > 0) LoadDispatchPage();
        var references = Messages.SelectMany(m => m.ToolCalls)
            .Where(t => t.Name is "delegate_task" or "send_message").Select(t => AgentDispatch.TaskId(t.ResultPreviewJson))
            .Concat(Messages.Select(m => m.TaskNotification is { Count: 1 } notice && notice.Id.StartsWith("dispatch-", StringComparison.Ordinal) ? notice.Id : null))
            .OfType<string>().Except(tasks.Select(t => t.Id)).ToArray();
        if (references.Length > 0 && id is not null && _conversationRepo is not null)
            tasks = tasks.Concat(_conversationRepo.DispatchCards(id, "references", ids: references)).ToArray();
        var ids = tasks.Select(t => t.Id).ToHashSet();
        foreach (var key in _dispatchCards.Keys.Where(key => !ids.Contains(key)).ToArray())
        {
            _dispatchCards[key].Dispose();
            _dispatchCards.Remove(key);
        }
        foreach (var task in tasks)
        {
            if (!AccountProvidersAllowed && MolaGptProviderIds.IsMolaGptAccount(task.ProviderId))
            {
                if (_dispatchCards.Remove(task.Id, out var orphan)) orphan.Dispose();
                continue;
            }
            var name = ExternalAgents.NameOfProvider(task.ProviderId) ?? "MolaGPT";
            var info = new JsonObject
            {
                ["id"] = task.Id, ["status"] = task.Status, ["started_at"] = task.CreatedAt,
                ["ended_at"] = task.EndedAt, ["model"] = task.ModelId, ["error"] = task.FailureText, ["state_text"] = task.StateText, ["can_stop"] = task.CanStop,
                ["label"] = $"{name} · {task.Title}" + (task.ModelId is null or "default" ? "" : $" · {task.ModelId}")
            };
            if (_dispatchCards.TryGetValue(task.Id, out var card)) card.UpdateServer(info);
            else _dispatchCards[task.Id] = card = new SubagentViewModel(task.Id, info) { ConversationId = task.ChildId };
            card.Dispatch = task;
        }
        foreach (var message in Messages) NameTaskNotice(message);
        RefreshAssignments();
        RefreshServerSubagents();
    }

    internal void RefreshAssignments()
    {
        if (ParentConversationId is not { } parent || ConversationId is not { } child || _conversationRepo is null) return;
        // A steered task can share the same start message. Only its original assignment owns that row.
        var assignments = _conversationRepo.DispatchMessages(child)
            .Where(t => t.Parent == parent && t.Start is not null).ToLookup(t => t.Start);
        foreach (var message in Messages)
        {
            if (message.MessageId is not { } id || message.TaskNotification is not { Count: 1, AgentMessage.Length: > 0 }) continue;
            foreach (var task in assignments[id])
                if (message.Content.Contains($"<message-id>{task.Id}</message-id>", StringComparison.Ordinal))
                    message.SetAssignmentStatus(task.Status);
        }
    }

    private void NameTaskNotice(MessageViewModel message)
    {
        if (message.TaskNotification is { Count: 1 } notice && _dispatchCards.TryGetValue(notice.Id, out var card))
            message.NameTaskNotice(card.Dispatch!.Title);
    }

    public void RefreshServerSubagents()
    {
        var current = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var externalBatch = (ActiveProvider is ExternalAgentProvider provider ? ExternalAgents.Info(provider.Agent).Key + ":" : null)
            + RoleContext.Agent?.SessionId;
        foreach (var child in _externalChildren)
            current["server:" + externalBatch + ":" + ServerSubagents.Text(child, "id")] = child;
        var snapshots = _pendingOlderMessages.Select(message => message.Subagents)
            .Concat(Messages.Select(message => message.ServerSubagents));
        foreach (var snapshot in snapshots)
            if (snapshot is { } batches)
                foreach (var batch in batches)
                {
                    if (ExternalAgents.IsBatch(batch.Key) && batch.Key != externalBatch) continue;
                    foreach (var agent in batch.Value!.AsArray().OfType<JsonObject>())
                    {
                        var key = "server:" + batch.Key + ":" + ServerSubagents.Text(agent, "id");
                        if (batch.Key == externalBatch && agent["model"] is null && current.TryGetValue(key, out var earlier))
                        {
                            var copy = (JsonObject)agent.DeepClone();
                            copy["model"] = earlier["model"]?.DeepClone();
                            current[key] = copy;
                        }
                        else current[key] = agent;
                    }
                }
        foreach (var item in Subagents.Where(item => item.IsServer && !current.ContainsKey(item.Id)).ToArray())
        {
            item.Dispose();
            Subagents.Remove(item);
        }
        foreach (var (id, agent) in current)
        {
            var item = Subagents.FirstOrDefault(item => item.Id == id);
            if (item is null) Subagents.Add(new SubagentViewModel(id, agent,
                id.StartsWith("server:claude:", StringComparison.Ordinal) ? StopClaudeTask : null));
            else item.UpdateServer(agent);
        }
        var byId = Subagents.ToDictionary(item => item.Id);
        foreach (var message in Messages)
        {
            if (message.ServerSubagents is null && message.InlineAgents.Count == 0 && message.ToolCalls.Count == 0) continue;
            var links = new List<(string? ToolId, SubagentViewModel Agent)>();
            if (message.ServerSubagents is { } groups)
            {
                foreach (var (batch, value) in groups)
                    if (value is JsonArray items)
                        foreach (var item in items.OfType<JsonObject>())
                            if (byId.TryGetValue("server:" + batch + ":" + ServerSubagents.Text(item, "id"), out var server)
                                && server.ExternalChildId is null) links.Add((null, server));
                var tools = message.ToolCalls.Where(t => t.Name == AgentTools.Task).Select(t => t.Id);
                foreach (var (id, toolId) in ServerSubagents.ExternalChildren(groups, tools))
                    if (byId.TryGetValue("server:" + id, out var agent)) links.Add((toolId, agent));
            }
            foreach (var tool in message.ToolCalls)
                if (tool.Name is "delegate_task" or "send_message" && AgentDispatch.TaskId(tool.ResultPreviewJson) is { } task
                    && _dispatchCards.TryGetValue(task, out var card))
                    links.Add((tool.Id, card));
                else if (tool.SpawnedAgentId is { } id && byId.TryGetValue(id, out var agent))
                    links.Add((tool.Id, agent));
            if (!links.SequenceEqual(message.InlineAgents)) message.InlineAgents = links;
        }
        UpdateTaskClock();
    }

    public void InspectTasks(IReadOnlyList<SubagentViewModel> agents)
    {
        if (agents.Count > 0 && Subagents.Contains(agents[0]))
            SubagentInspectRequested?.Invoke(agents.Count == 1 ? agents[0].Id : null);
    }

    public void InspectServerSubagent(string batch)
    {
        RefreshServerSubagents();
        var matches = Subagents.Where(item => item.Id.StartsWith("server:" + batch + ":", StringComparison.Ordinal)).ToArray();
        if (matches.Length > 0) SubagentInspectRequested?.Invoke(matches.Length == 1 ? matches[0].Id : null);
    }

    private void RestoreSubagents(string conversationId, IReadOnlyList<PreparedMessage> messages, string? providerId)
    {
        if (_tasks is null) return;
        var latest = new Dictionary<string, (StoredSubagent Agent, DateTimeOffset StartedAt)>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role != ChatMessage.RoleAssistant || message.ToolCalls is null) continue;
            foreach (var tool in message.ToolCalls)
            {
                if (SubagentTool.ReadStored(tool) is { } agent)
                    latest[agent.AgentId] = (agent, DateTimeOffset.FromUnixTimeMilliseconds(message.CreatedAt));
            }
        }
        foreach (var (agent, startedAt) in latest.Values)
            _tasks.RestoreAgent(conversationId, agent, providerId ?? string.Empty, startedAt);
    }

    // Remote history can be opened without loading this conversation on the desktop.
    // Reading its summaries must not register tasks or change delivery to the parent.
    public static Dictionary<string, StoredSubagent> ReadStoredSubagents(IEnumerable<MessageRow> messages)
    {
        var latest = new Dictionary<string, StoredSubagent>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role != ChatMessage.RoleAssistant || message.Meta is not { } meta
                || (!meta.Contains(SubagentTool.ToolName, StringComparison.Ordinal)
                    && !meta.Contains(SubagentTool.FollowupToolName, StringComparison.Ordinal))) continue;
            try
            {
                using var doc = JsonDocument.Parse(meta);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var tool in ParseToolCalls(doc.RootElement) ?? [])
                    if (SubagentTool.ReadStored(tool) is { } agent) latest[agent.AgentId] = agent;
            }
            catch (JsonException) { /* A malformed old message must not prevent opening the conversation. */ }
        }
        return latest;
    }

    private void RestoreTaskStates(IReadOnlyList<PreparedMessage> messages)
    {
        _storedTaskStates.Clear();
        foreach (var message in messages)
        {
            var tools = (message.RetryAttempts ?? []).SelectMany(attempt => attempt.ToolCalls ?? [])
                .Concat(message.ToolCalls ?? []);
            foreach (var tool in tools)
                if (BackgroundTaskId(tool) is { } id && tool.TaskState is { } state && state != "running")
                    _storedTaskStates[id] = state;
        }
    }

    /// <summary>A card that started a task shows the task, not the call — the call
    /// finished the moment the task began.</summary>
    public void ApplyTaskStates()
    {
        if (_tasks is null || string.IsNullOrEmpty(ConversationId)) return;
        foreach (var message in Messages)
        {
            if (SyncMessageTaskStates(message, ConversationId!))
                _ = TrySaveAsync(() => SaveInProgressMessageAsync(ConversationId, message));
        }
    }

    private bool SyncMessageTaskStates(MessageViewModel message, string conversationId)
    {
        if (_tasks is null) return false;
        var changed = false;
        foreach (var tool in message.ToolCalls)
        {
            foreach (var item in tool.TaskCardItems)
                if (item.TaskId is { } taskId)
                    item.TaskState = ResolveTaskState(conversationId, taskId, item.TaskState);
            if (tool.BackgroundTaskId is not { } id) continue;
            var state = ResolveTaskState(conversationId, id, tool.TaskState);
            if (tool.TaskState == state) continue;
            tool.TaskState = state;
            changed = true;
        }

        if (message.RetryAttempts is { } attempts)
        {
            var retryChanged = false;
            var updated = attempts.Select(attempt =>
            {
                if (attempt.ToolCalls is null) return attempt;
                var tools = attempt.ToolCalls.Select(tool =>
                {
                    var id = BackgroundTaskId(tool);
                    if (id is null) return tool;
                    var state = ResolveTaskState(conversationId, id, tool.TaskState);
                    if (tool.BackgroundTaskId == id && tool.TaskState == state) return tool;
                    changed = true;
                    retryChanged = true;
                    return tool with { BackgroundTaskId = id, TaskState = state };
                }).ToArray();
                return attempt with { ToolCalls = tools };
            }).ToArray();
            if (retryChanged) message.RetryAttempts = updated;
        }
        return changed;
    }

    private string? ResolveTaskState(string conversationId, string id, string? storedState) =>
        _tasks?.Find(conversationId, id) is { } task
            ? TaskTools.StatusName(task.Status)
            : _storedTaskStates.TryGetValue(id, out var state) ? state
                : storedState is null or "running" ? "interrupted" : storedState;

    private static string? BackgroundTaskId(ToolCallDelta tool)
    {
        if (tool.BackgroundTaskId is { } id) return id;
        if (tool.ResultPreviewJson is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(tool.ResultPreviewJson);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("background", out var background)
                   && background.ValueKind == JsonValueKind.True
                   && root.TryGetProperty("task_id", out var taskId)
                   && taskId.ValueKind == JsonValueKind.String
                ? taskId.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private async void StopClaudeTask(string id)
    {
        if (ActiveProvider is not ExternalAgentProvider provider || ConversationId is not { } conversation) return;
        try { await provider.StopBackgroundAsync(conversation, id); }
        catch (ExternalAgentException ex) { System.Diagnostics.Trace.TraceWarning(ex.Message); }
    }

    public void StopTask(string taskId)
    {
        if (_tasks is null || string.IsNullOrEmpty(ConversationId)) return;
        _tasks.Stop(ConversationId!, taskId);
    }

    private void UpdateTaskClock()
    {
        HasRunningSubagents = Subagents.Any(a => a.IsRunning) || _dispatchCards.Values.Any(a => a.IsRunning);
        if (ConversationTasks.Count == 0 && !HasRunningSubagents)
        {
            _taskClock?.Dispose();
            _taskClock = null;
            return;
        }
        _taskClock ??= new Timer(_ =>
        {
            void Tick()
            {
                foreach (var chip in ConversationTasks) chip.Tick();
                foreach (var agent in Subagents) agent.Tick();
                foreach (var card in _dispatchCards.Values.Where(c => c.IsRunning)) card.Tick();
            }
            _post?.Invoke(Tick);
        }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>Whether a conversation still exists and is not in the bin.</summary>
    public bool ConversationIsLive(string conversationId) =>
        _conversationRepo?.Get(conversationId) is { DeletedAt: null };

    public string ConversationTitleOf(string conversationId) =>
        ConversationId == conversationId
            ? ConversationTitle
            : _conversationRepo?.Get(conversationId)?.Title is { Length: > 0 } title ? title : "新对话";

    // ---- messages into a conversation that may not be on screen -----------------

    /// <summary>
    /// Write a message into <paramref name="conversationId"/>, whether or not it is
    /// the conversation on screen: a background turn can take in a queued message,
    /// or be woken by a notification, while the user is reading something else.
    /// </summary>
    public MessageViewModel AppendMessageTo(
        string conversationId, string role, string content, string? parentId,
        IReadOnlyList<AttachmentChip>? attachments = null)
    {
        var vm = new MessageViewModel(role, content, DateTimeOffset.UtcNow)
        {
            ParentMessageId = parentId,
            Attachments = attachments
        };
        PersistMessage(vm, conversationId);
        vm.VersionSelected += OnMessageVersionSelected;
        if (ConversationId == conversationId)
        {
            NameTaskNotice(vm);
            Messages.Add(vm);
        }
        TouchConversation(conversationId);
        return vm;
    }

    /// <summary>A new, still-streaming reply after <paramref name="parent"/>, carrying
    /// over the labels of the reply it continues.</summary>
    public MessageViewModel BeginAssistantMessageFor(string conversationId, MessageViewModel? parent, MessageViewModel labels)
    {
        var vm = new MessageViewModel(ChatMessage.RoleAssistant, string.Empty, DateTimeOffset.UtcNow)
        {
            ParentMessageId = parent?.MessageId ?? _messageRepo?.GetActiveLeaf(conversationId)?.Id,
            IsStreaming = true,
            ModelLabel = labels.ModelLabel,
            ProviderLabel = labels.ProviderLabel,
            PersonaId = labels.PersonaId,
            PersonaName = labels.PersonaName,
            PersonaAvatar = labels.PersonaAvatar,
            AutoCollapseThinkingOnComplete = AutoCollapseThinking
        };
        vm.StartPending(false);
        vm.VersionSelected += OnMessageVersionSelected;
        if (ConversationId == conversationId) Messages.Add(vm);
        return vm;
    }

    // ---- branching into a new conversation ---------------------------------------

    /// <summary>
    /// A conversation made from an exchange held outside the main window (the selection
    /// assistant's): stored as it is, and marked out of sync so the first send seeds the
    /// agent's empty transcript with these messages.
    /// </summary>
    public ConversationBranch? CreateConversation(string providerId, string modelId, string title, IReadOnlyList<ChatMessage> messages)
    {
        if (_conversationRepo is null || _messageRepo is null || messages.Count == 0) return null;
        var id = ComposerViewModel.CreateWebCompatibleConversationId();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var row = new ConversationRow
        {
            Id = id,
            Title = title,
            ModelId = modelId,
            ProviderId = providerId,
            CreatedAt = now,
            UpdatedAt = now,
            RoleContextJson = RoleJson.Serialize(new ConversationRoleContext
            {
                NeedsHistorySync = true,
                HistoryRevision = Guid.NewGuid().ToString("N")
            })
        };
        _conversationRepo.CreateWithMessages(row, messages
            .Select((message, index) => new MessageRow(
                Guid.NewGuid().ToString("N"), id, message.Role, message.AsText(), null, now + index, null))
            .ToList());
        return new ConversationBranch(id, title, providerId, null, null);
    }

    /// <summary>
    /// Take the conversation up to <paramref name="message"/> into a conversation of
    /// its own, 「分支 · 原标题」: messages, working directory and agent transcript
    /// all copied, so the two go on independently.
    ///
    /// At an answer, the branch includes it and can be continued at once. At a user
    /// message, the branch stops just before it and hands its text back for the input
    /// box — the point of branching there is to say it differently.
    /// </summary>
    public async Task<ConversationBranch?> BranchToNewConversationAsync(MessageViewModel message, CancellationToken ct = default)
    {
        var sourceId = ConversationId;
        if (!CanBranch || string.IsNullOrEmpty(sourceId) || message.MessageId is null
            || _conversationRepo is null || _messageRepo is null)
            return null;
        return await BranchFromAsync(sourceId, message, ct);
    }

    internal async Task<ConversationBranch?> BranchFromAsync(string sourceId, MessageViewModel message, CancellationToken ct)
    {
        var source = _conversationRepo?.Get(sourceId);
        if (_conversationRepo is null || source is not { DeletedAt: null } || _messageRepo is null) return null;
        var history = _messageRepo.List(sourceId);
        var index = history.ToList().FindIndex(row => row.Id == message.MessageId);
        if (index < 0) throw new InvalidOperationException("找不到分支消息。");

        var atUser = message.Role == ChatMessage.RoleUser && !message.IsTaskNotification;
        var kept = history.Take(atUser ? index : index + 1).ToList();
        if (kept.Count == 0 && !atUser) return null;

        var contextJson = source.RoleContextJson;
        string? forkId = null;
        var provider = sourceId == ConversationId ? ActiveProvider : _providers.GetById(source.ProviderId ?? string.Empty);
        if (provider is ExternalAgentProvider external)
        {
            if (!external.Features.ForkFromMessage) throw new InvalidOperationException("此引擎不支持从回答创建分支。");
            if (message.RetryAttempts is { Count: > 1 } attempts && message.RetryCurrentIndex != attempts.Count - 1)
                throw new InvalidOperationException("请切回最新回答版本后再建立分支。");
            var context = RoleJson.Deserialize<ConversationRoleContext>(contextJson);
            if (message.Role != ChatMessage.RoleAssistant || context.Agent?.SessionId is not { } sessionId) return null;
            var prompts = kept.Where(m => m.Role == ChatMessage.RoleUser).Select(m => m.Content).ToArray();
            var folder = source.WorkDir ?? (sourceId == ConversationId ? ActiveProject : Projects?.Find(source.ProjectId))?.Path
                ?? PythonExecutionTool.GetSessionDirectory(sourceId);
            (forkId, context.Agent.PendingFork) = await external.ForkAsync(folder, sessionId, context.Agent.PendingFork, prompts, retry: false, ct, message.AgentMessageId);
            context.Agent.SessionId = forkId;
            context.Agent.ApprovalMode = default;
            contextJson = RoleJson.Serialize(context);
        }

        var branchId = ComposerViewModel.CreateWebCompatibleConversationId();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var baseTitle = string.IsNullOrWhiteSpace(source.Title) ? "无标题对话" : source.Title.Trim();
        var title = baseTitle.StartsWith("分支 · ", StringComparison.Ordinal) ? baseTitle : "分支 · " + baseTitle;
        var row = new ConversationRow
        {
            Id = branchId,
            Title = title,
            ModelId = source.ModelId,
            ProviderId = source.ProviderId,
            CreatedAt = now,
            UpdatedAt = now,
            SystemPrompt = source.SystemPrompt,
            PersonaId = source.PersonaId,
            SystemPromptMode = source.SystemPromptMode,
            RoleContextJson = contextJson,
            ProjectId = source.ProjectId,
            WorkDir = source.WorkDir
        };
        _conversationRepo.CreateWithMessages(row, kept
            .Select(item => new MessageRow(
                Guid.NewGuid().ToString("N"), branchId, item.Role, item.Content, item.Meta, item.CreatedAt, null))
            .ToList(), forkId);

        await Task.Run(() => CopyWorkspace(sourceId!, branchId), ct).ConfigureAwait(true);

        if (_providers.GetById(source.ProviderId ?? string.Empty) is PiWorkProvider agent)
        {
            var userTurns = kept.Count(item => item.Role == ChatMessage.RoleUser);
            // An edit the agent has not seen yet means its transcript and the
            // messages disagree; -1 makes the copy fall back to the messages.
            var sourceUserTurns = RoleContext.NeedsHistorySync
                ? -1
                : history.Count(item => item.Role == ChatMessage.RoleUser);
            var fallback = kept
                .Where(item => item.Role is ChatMessage.RoleUser or ChatMessage.RoleAssistant)
                .Select(item => new ChatMessage(item.Role, item.Content))
                .ToList();
            try
            {
                await agent.BranchSessionAsync(
                    sourceId!, branchId, userTurns, sourceUserTurns, fallback,
                    source.ModelId ?? ActiveModel?.Id ?? agent.Models.FirstOrDefault()?.Id ?? string.Empty,
                    ct).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The messages are already there; the agent rebuilds its history
                // from them on the first turn it cannot find a transcript for.
                DiagnosticBranchError = ex.Message;
            }
        }

        return new ConversationBranch(
            branchId,
            title,
            row.ProviderId,
            _personas?.Find(row.PersonaId)?.Name,
            atUser ? message.Content : null);
    }

    /// <summary>Why the last branch fell back to rebuilding the agent's history, if
    /// it did. Diagnostic only.</summary>
    public string? DiagnosticBranchError { get; private set; }

    /// <summary>Scratch the branch does not need: caches and the source's own task
    /// scaffolding. Everything else — outputs, uploads, installed packages — comes
    /// along, so the branch starts where the source was.</summary>
    private static readonly HashSet<string> BranchSkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tasks", ".uv-cache", ".pip-cache", "__pycache__", ".matplotlib"
    };

    private static void CopyWorkspace(string sourceConversationId, string targetConversationId)
    {
        var source = PythonExecutionTool.GetSessionDirectory(sourceConversationId);
        if (!Directory.Exists(source)) return;
        var target = PythonExecutionTool.GetSessionDirectory(targetConversationId);
        CopyDirectory(source, target);
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            try { File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: false); }
            catch (IOException) { /* in use or already there; the rest still copies */ }
            catch (UnauthorizedAccessException) { }
        }
        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(directory);
            if (BranchSkippedDirectories.Contains(name)) continue;
            CopyDirectory(directory, Path.Combine(target, name));
        }
    }
}
