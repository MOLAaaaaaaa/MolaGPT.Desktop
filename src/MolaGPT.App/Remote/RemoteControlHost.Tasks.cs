using System.Text.Json.Nodes;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Tasks;
using MolaGPT.Storage.Repositories;

namespace MolaGPT.App.Remote;

public sealed partial class RemoteControlHost
{
    // Only the state tick writes these fingerprints.
    private readonly Dictionary<string, (string Fingerprint, string[] Ids)> _tasksSent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _dispatchVersions = new(StringComparer.Ordinal);
    private bool _watchingRunningTasks;
    private readonly Dictionary<string, AgentWatch> _agentWatches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, StoredSubagent>> _workHistory = new(StringComparer.Ordinal);
    private long _agentWatchSeq;

    private sealed class AgentWatch(string conversationId, string agentId, long id, JsonArray items, bool hasEarlier, long version)
    {
        public string ConversationId { get; } = conversationId;
        public string AgentId { get; } = agentId;
        /// <summary>For an external sub-agent, its status when last read.</summary>
        public string? ExternalStatus;
        public long Id { get; } = id;
        public bool Ready;
        public JsonArray Items = items;
        public bool HasEarlier = hasEarlier;
        public long Version = version;
    }

    private Func<string, string?>? TaskStates(string conversationId) =>
        _chat.Tasks is { } tasks
            ? id => tasks.Find(conversationId, id) is { } task ? TaskTools.StatusName(task.Status) : null
            : null;

    private void OnDispatchChanged(string id)
    {
        // An archive/restore outside the latest 32 rows also invalidates open pages.
        lock (_gate)
            if (_subscriptions.Values.Any(mine => mine.ContainsKey(id)))
                _dispatchVersions[id] = _dispatchVersions.GetValueOrDefault(id) + 1;
        MarkStateSyncNeeded();
        ScheduleList(TimeSpan.Zero);
    }

    private JsonObject TasksJson(string conversationId)
    {
        var tasks = _chat.Tasks is { } registry ? RemoteTasks.List(registry, conversationId)
            : new JsonObject { ["running"] = new JsonArray(), ["agents"] = new JsonArray() };
        var agents = tasks["agents"]!.AsArray();
        Dictionary<string, StoredSubagent>? history;
        lock (_gate)
        {
            history = _workHistory.GetValueOrDefault(conversationId);
            tasks["dispatchVersion"] = _dispatchVersions.GetValueOrDefault(conversationId);
        }
        if (history is not null)
        {
            var live = agents.OfType<JsonObject>().Select(a => Text(a, "id")).ToHashSet();
            foreach (var agent in history.Values)
                if (!live.Contains(agent.AgentId))
                    agents.Add(new JsonObject
                    {
                        ["id"] = agent.AgentId, ["label"] = agent.Label, ["model"] = agent.ModelId,
                        ["status"] = TaskTools.StatusName(agent.Status)
                    });
        }
        foreach (var agent in ExternalAgentsFor(conversationId)) agents.Add(agent);
        foreach (var task in DispatchRows(conversationId, "recent")) agents.Add(DispatchJson(task));
        var summary = _conversations.DispatchSummary(conversationId, DispatchProviderAllowed);
        tasks["attentionCount"] = summary.AttentionCount;
        tasks["dispatchHistory"] = summary.Available;
        return tasks;
    }

    private bool DispatchProviderAllowed(string? providerId) =>
        _composer.RemoteProviderAllowed(providerId) && (_chat.AccountProvidersAllowed || !MolaGptProviderIds.IsMolaGptAccount(providerId));

    private IEnumerable<DispatchCard> DispatchRows(string id, string filter, long before = long.MaxValue, string[]? ids = null) =>
        _conversations.DispatchCards(id, filter, before, ids, DispatchProviderAllowed);

    private static JsonObject DispatchJson(DispatchCard task) => new()
    {
        ["id"] = task.Id, ["conversationId"] = task.ChildId, ["label"] = task.Label,
        ["model"] = task.ModelId, ["failure"] = task.FailureText,
        ["status"] = task.Status == "stopped" ? "cancelled" : task.Status,
        ["waitReason"] = task.WaitReason, ["workspace"] = task.Workspace, ["canStop"] = task.CanStop,
        ["reportMode"] = task.ReportMode, ["report"] = task.Report, ["reportText"] = task.ReportText, ["stalled"] = task.Stalled,
        ["archived"] = task.Archived, ["canArchive"] = task.CanArchive, ["canRetry"] = task.CanRetry, ["canResume"] = task.CanResume,
        ["elapsedMs"] = (task.EndedAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) - task.CreatedAt
    };

    private JsonArray DispatchReferences(string parent, JsonArray messages)
    {
        var ids = messages.OfType<JsonObject>()
            .SelectMany(m => (m["meta"]?["tool_calls"] as JsonArray ?? []).OfType<JsonObject>())
            .Select(t => Text(t, "agent_id")).OfType<string>()
            .Where(id => id.StartsWith("dispatch-", StringComparison.Ordinal)).Distinct().ToArray();
        return ids.Length == 0 ? [] : new JsonArray(DispatchRows(parent, "references", ids: ids).Select(DispatchJson).ToArray());
    }

    private async Task<JsonObject> DispatchActionAsync(string peer, JsonObject args)
    {
        var id = RequiredConversation(args);
        lock (_gate)
            if (!_subscriptions.TryGetValue(peer, out var open) || !open.ContainsKey(id))
                throw new RemoteError("not_open", "请先打开对话");
        var action = Text(args, "action") ?? "list";
        if (action == "list")
        {
            var filter = Text(args, "filter") ?? "history";
            if (filter is not ("history" or "attention" or "archive"))
                throw new RemoteError("bad_request", "无效的任务筛选");
            var page = _conversations.DispatchCards(id, filter, Long(args, "before") ?? long.MaxValue, allowed: DispatchProviderAllowed);
            return new JsonObject
            {
                ["agents"] = new JsonArray(page.Take(32).Select(DispatchJson).ToArray()),
                ["next"] = page.Count > 32 ? page[31].Cursor : null
            };
        }
        var task = Text(args, "taskId");
        if (action is not ("resume" or "retry" or "archive" or "restore" or "dismiss" or "tidy"))
            throw new RemoteError("bad_request", "无效的任务操作");
        await _onUi(() =>
        {
            try
            {
                CheckAccess(args);
                if (action != "tidy" && (task is null || !DispatchRows(id, "references", ids: [task]).Any()))
                    throw new RemoteError("bad_request", "无效的任务操作");
                var tidyProviders = action == "tidy"
                    ? _providers.Providers.Select(p => p.Id).Where(DispatchProviderAllowed).ToArray()
                    : null;
                if (action is "resume" or "retry") _composer.MarkRemoteInput(id);
                if (!_composer.ManageDispatch(id, task ?? "", action, tidyProviders)) throw new RemoteError("resolved", "任务状态已更新");
            }
            catch (InvalidOperationException ex) { throw new RemoteError("conflict", ex.Message); }
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return new JsonObject();
    }

    private async Task<JsonObject> StopTaskAsync(JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        var taskId = Text(args, "taskId") ?? throw new RemoteError("bad_request", "缺少任务标识");
        var stopped = false;
        await _onUi(() =>
        {
            if (taskId.StartsWith("dispatch-", StringComparison.Ordinal))
            {
                if (!DispatchRows(conversationId, "references", ids: [taskId]).Any()) throw AccessDenied();
                try { _composer.StopDispatchTask(conversationId, taskId); }
                catch (InvalidOperationException ex) { throw new RemoteError("conflict", ex.Message); }
                stopped = true;
                return Task.CompletedTask;
            }
            if (_chat.Tasks is not { } tasks || tasks.Find(conversationId, taskId) is not { } task)
                throw new RemoteError("not_found", "任务不存在");
            if (!task.IsRunning || !tasks.Stop(conversationId, taskId))
                throw new RemoteError("resolved", "任务已结束");
            stopped = true;
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return new JsonObject { ["stopped"] = stopped };
    }

    private async Task<JsonObject> AgentOpenAsync(string peer, JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        var agentId = Text(args, "agentId") ?? throw new RemoteError("bad_request", "缺少子代理标识");
        lock (_gate)
            if (!_subscriptions.TryGetValue(peer, out var active) || !active.ContainsKey(conversationId))
                throw new RemoteError("not_open", "请先打开对话");
        if (ExternalAgentStatusOf(conversationId, agentId) is { } status)
        {
            var (items, hasEarlier) = await ReadExternalAgentAsync(conversationId, agentId).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_subscriptions.TryGetValue(peer, out var current) || !current.ContainsKey(conversationId))
                    throw new RemoteError("not_open", "请先打开对话");
                var watch = new AgentWatch(conversationId, agentId, ++_agentWatchSeq, items, hasEarlier, 0) { ExternalStatus = status == "history" ? ExternalAgentStatusOf(conversationId, agentId) ?? status : status };
                _agentWatches[peer] = watch;
                return new JsonObject { ["watch"] = watch.Id, ["activities"] = items, ["hasEarlier"] = hasEarlier };
            }
        }
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(peer, out var mine) || !mine.ContainsKey(conversationId))
                throw new RemoteError("not_open", "请先打开对话");
            var tasks = _chat.Tasks;
            var agent = tasks?.FindAgent(conversationId, agentId);
            var version = agent?.Version ?? -1;
            IReadOnlyList<AgentActivity> activities;
            if (tasks is not null && agent is not null &&
                !(agent.LatestTaskId is { } taskId && tasks.Find(conversationId, taskId) is { IsRestored: true }))
                activities = tasks.ListAgentActivities(conversationId, agentId, RemoteTasks.MaxActivities + 1);
            else if (_workHistory.GetValueOrDefault(conversationId)?.GetValueOrDefault(agentId) is { } stored)
            {
                var records = new List<AgentActivity>();
                if (!string.IsNullOrWhiteSpace(stored.Task)) records.Add(new("task", "task", "任务", "completed", stored.Task, null, 1));
                if (!string.IsNullOrWhiteSpace(stored.Report)) records.Add(new("report", "text", "报告", "completed", stored.Report, null, 1));
                activities = records;
            }
            else throw new RemoteError("not_found", "子代理的活动记录已不可用");
            var (items, hasEarlier) = RemoteTasks.Activities(activities);
            var watch = new AgentWatch(conversationId, agentId, ++_agentWatchSeq, items, hasEarlier, version);
            _agentWatches[peer] = watch;
            MarkStateSyncNeeded();
            return new JsonObject { ["watch"] = watch.Id, ["activities"] = items, ["hasEarlier"] = hasEarlier };
        }
    }

    private void FinishAgentOpen(string peer)
    {
        lock (_gate)
            if (_agentWatches.TryGetValue(peer, out var watch)) watch.Ready = true;
    }

    private JsonObject AgentClose(string peer)
    {
        lock (_gate) _agentWatches.Remove(peer);
        return new JsonObject();
    }

    private void PushTaskChanges(HashSet<string> open, bool dirty)
    {
        foreach (var id in _tasksSent.Keys)
            if (!open.Contains(id))
            {
                _tasksSent.Remove(id);
                lock (_gate)
                {
                    _externalAgents.Remove(id);
                    _workHistory.Remove(id);
                    _dispatchVersions.Remove(id);
                }
            }
        // Task start/end and subscription changes mark the snapshot dirty.
        // While a task runs, its current action can also change between events.
        if (!dirty && !_watchingRunningTasks && _tasksSent.Count == open.Count) return;
        _watchingRunningTasks = false;
        foreach (var id in open)
        {
            var data = TasksJson(id);
            _watchingRunningTasks |= data["running"] is JsonArray { Count: > 0 };
            var stable = (JsonObject)data.DeepClone();
            foreach (var items in stable.Select(pair => pair.Value).OfType<JsonArray>())
                foreach (var item in items.OfType<JsonObject>()) item.Remove("elapsedMs");
            var fingerprint = stable.ToJsonString();
            var previous = _tasksSent.GetValueOrDefault(id);
            if (previous.Fingerprint == fingerprint) continue;
            var agents = data["agents"]!.AsArray();
            var ids = agents.OfType<JsonObject>().Where(a => a["conversationId"] is not null)
                .Select(a => Text(a, "id")).OfType<string>().ToArray();
            // Send the final state once when an old task drops out of the recent window.
            // Otherwise a transcript that already references it keeps showing "回报中".
            if (previous.Ids is { Length: > 0 } prior && prior.Except(ids).ToArray() is { Length: > 0 } missing)
                foreach (var task in DispatchRows(id, "references", ids: missing))
                    agents.Add(DispatchJson(task));
            Push(id, "tasks", data);
            _tasksSent[id] = (fingerprint, ids);
        }
    }

    private void PushAgentActivity()
    {
        List<(string Peer, AgentWatch Watch)> watches;
        lock (_gate)
        {
            if (_agentWatches.Count == 0) return;
            foreach (var peer in _agentWatches.Where(p => !_subscriptions.TryGetValue(p.Key, out var mine)
                         || !mine.ContainsKey(p.Value.ConversationId)).Select(p => p.Key).ToList())
                _agentWatches.Remove(peer);
            watches = _agentWatches.Where(p => p.Value.Ready).Select(p => (p.Key, p.Value)).ToList();
        }
        foreach (var (peer, watch) in watches)
        {
            if (watch.ExternalStatus is { } read)
            {
                if (ExternalAgentStatusOf(watch.ConversationId, watch.AgentId) is not { } status || status == read) continue;
                watch.ExternalStatus = status;
                _ = RefreshExternalAgentAsync(peer, watch);
                continue;
            }
            if (_chat.Tasks is not { } registry) continue;
            var version = registry.FindAgent(watch.ConversationId, watch.AgentId)?.Version ?? -1;
            if (version == watch.Version) continue;
            var (current, hasEarlier) = RemoteTasks.Activities(
                registry.ListAgentActivities(watch.ConversationId, watch.AgentId, RemoteTasks.MaxActivities + 1));
            var previous = watch.Items.OfType<JsonObject>().ToDictionary(item => Text(item, "id")!);
            var ids = current.OfType<JsonObject>().Select(item => Text(item, "id")!).ToHashSet();
            var reset = previous.Keys.Any(id => !ids.Contains(id));
            var changes = new JsonArray();
            foreach (var item in current.OfType<JsonObject>())
            {
                var id = Text(item, "id")!;
                if (!reset && previous.TryGetValue(id, out var before))
                {
                    if (JsonNode.DeepEquals(before, item)) continue;
                    // Append only while the displayed window still has the same prefix.
                    if (Text(item, "kind") is "text" or "thinking"
                        && item["truncated"] is null && before["truncated"] is null
                        && Text(before, "text") is { } oldText && Text(item, "text") is { } text
                        && text.StartsWith(oldText, StringComparison.Ordinal))
                    {
                        changes.Add(new JsonObject { ["id"] = id, ["append"] = text[oldText.Length..] });
                        continue;
                    }
                }
                changes.Add(item.DeepClone());
            }
            if (changes.Count == 0 && hasEarlier == watch.HasEarlier)
            {
                watch.Version = version;
                continue;
            }
            lock (_gate)
            {
                if (!_agentWatches.TryGetValue(peer, out var active) || !ReferenceEquals(active, watch)) continue;
                PushTo(peer, watch.ConversationId, "agent", new JsonObject
                {
                    ["watch"] = watch.Id, ["agentId"] = watch.AgentId, ["items"] = changes,
                    ["reset"] = reset, ["hasEarlier"] = hasEarlier
                });
                watch.Items = current;
                watch.HasEarlier = hasEarlier;
                watch.Version = version;
            }
        }
    }
}
