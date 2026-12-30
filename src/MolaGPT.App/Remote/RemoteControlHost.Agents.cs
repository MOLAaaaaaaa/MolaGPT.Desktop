using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;
using MolaGPT.Core.Remote;
using MolaGPT.Storage;
using MolaGPT.ViewModels;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.App.Remote;

/// <summary>Conversations that run on Claude Code or Codex: their approvals, and the
/// sessions started in the terminal a phone can continue.</summary>
public sealed partial class RemoteControlHost
{
    /// <summary>Beyond this a phone decides better at the desktop, and is told so.</summary>
    private const int CommandLimit = 8 * 1024;
    private const int ChangesLimit = 96 * 1024;

    private readonly AgentApprovalService? _agentApprovals;

    /// <summary>These approvals wait on the desktop whether or not a phone is there, so
    /// every phone that opens the conversation sees them, unlike the ones offered to
    /// <see cref="Offer"/>.</summary>
    private void OnAgentApprovalsChanged(string conversationId)
    {
        List<PendingApproval> added = [];
        List<PendingApproval> settled;
        lock (_gate)
        {
            var waiting = _agentApprovals!.Pending(conversationId);
            settled = _approvals.Values
                .Where(p => p.IsAgent && p.Prompt.ConversationId == conversationId && waiting.All(w => w.Id != p.Prompt.RequestId))
                .ToList();
            foreach (var request in waiting)
            {
                if (_approvals.ContainsKey(request.Id)) continue;
                var pending = new PendingApproval(this, AgentPrompt(request)) { IsAgent = true };
                _approvals[request.Id] = pending;
                added.Add(pending);
            }
        }
        foreach (var pending in settled)
            Resolve(pending, pending.PhoneDecision ?? RemoteApprovalDecisions.Once, pending.PhoneDecision is null ? "desktop" : "phone");
        foreach (var pending in added) PushApproval(pending);
        if (added.Count == 0) return;
        Push(conversationId, "state", StateJson(conversationId, true));
        ScheduleList(TimeSpan.Zero);
    }

    private void AnswerAgent(PendingApproval pending, string decision, string? note)
    {
        pending.PhoneDecision = decision;
        var answer = new AgentApprovalAnswer(decision switch
        {
            RemoteApprovalDecisions.Once => AgentApprovalDecision.AllowOnce,
            RemoteApprovalDecisions.Session => AgentApprovalDecision.AllowSession,
            RemoteApprovalDecisions.Plan => AgentApprovalDecision.ApprovePlan,
            RemoteApprovalDecisions.PlanAuto => AgentApprovalDecision.ApprovePlanAutoReview,
            _ => AgentApprovalDecision.Deny
        }, string.IsNullOrWhiteSpace(note) ? null : note.Trim());
        if (!_agentApprovals!.Answer(pending.Prompt.RequestId, answer)) throw new RemoteError("resolved", "审批已处理");
    }

    private static RemoteApprovalPrompt AgentPrompt(AgentApprovalRequest request)
    {
        var options = request.Kind == AgentApprovalKind.Plan
            ? request.AllowPlanAuto
                ? new[] { RemoteApprovalDecisions.Plan, RemoteApprovalDecisions.PlanAuto, RemoteApprovalDecisions.Deny }
                : [RemoteApprovalDecisions.Plan, RemoteApprovalDecisions.Deny]
            : request.SessionGrant is null
                ? [RemoteApprovalDecisions.Once, RemoteApprovalDecisions.Deny]
                : [RemoteApprovalDecisions.Once, RemoteApprovalDecisions.Session, RemoteApprovalDecisions.Deny];
        var command = request.Command;
        return new RemoteApprovalPrompt(
            request.Id,
            request.ConversationId,
            request.Kind switch
            {
                AgentApprovalKind.Command => "agent_command",
                AgentApprovalKind.FileChange => "agent_files",
                AgentApprovalKind.Plan => "agent_plan",
                _ => "agent_tool"
            },
            request.ToolName ?? request.AgentName,
            request.Kind switch
            {
                AgentApprovalKind.Command => "运行命令",
                AgentApprovalKind.FileChange => "修改文件",
                AgentApprovalKind.Plan => "执行计划",
                _ => request.ToolName ?? "使用工具"
            },
            request.Reason,
            Clip(request.ArgumentsJson, CommandLimit),
            Clip(command, CommandLimit),
            command is null ? null : request.WorkingDirectory,
            [],
            options,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            request.Changes is { Count: > 0 } changes
                ? RemoteProjection.FileChanges(changes, ChangesLimit, request.WorkingDirectory)
                : null,
            request.SessionGrantLabel,
            command?.Length > CommandLimit || request.ArgumentsJson?.Length > CommandLimit);
    }

    private static string? Clip(string? text, int limit) => text is null || text.Length <= limit ? text : text[..limit] + "…";

    private static ToolPermissionMode? ModeOf(string? mode) => mode switch
    {
        "approval" => ToolPermissionMode.Approval,
        "auto" => ToolPermissionMode.AutoReview,
        "full" => ToolPermissionMode.FullAccess,
        _ => null
    };

    private static string RequiredMessage(JsonObject args) =>
        Text(args, "messageId") ?? throw new RemoteError("bad_request", "缺少消息标识");

    // The queue belongs to the live desktop turn. Only previews travel in snapshots.
    private JsonArray PendingInputsJson(string id) => new(_composer.PendingInputs(id)
        .Select(input => (JsonNode)new JsonObject
        {
            ["id"] = input.Id, ["preview"] = input.Preview, ["followUp"] = input.IsFollowUp
        }).ToArray());

    private void PushPendingInputs(string id)
    {
        if (HasSubscribers(id)) Push(id, "inputs", new JsonObject
        {
            ["pendingInputs"] = PendingInputsJson(id),
            ["queueDefault"] = _composer.QueueDuringTaskByDefault
        });
    }

    private async Task<JsonObject> SetInputDefaultAsync(string peer, JsonObject args)
    {
        var id = RequiredConversation(args);
        var queue = Bool(args, "queueDefault") ?? throw new RemoteError("bad_request", "缺少默认发送方式");
        await _onUi(() =>
        {
            RequireInputSubscription(peer, id);
            if (_composer.DescribeRemoteSettings(id) is null) throw new RemoteError("read_only", "此对话不支持远程操作");
            _composer.SetRunningSendDefault(queue);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return new JsonObject { ["queueDefault"] = queue };
    }

    private void RequireInputSubscription(string peer, string id)
    {
        lock (_gate)
            if (!_subscriptions.TryGetValue(peer, out var mine) || !mine.ContainsKey(id))
                throw new RemoteError("not_open", "请先打开对话");
    }

    private async Task<JsonObject> ChangeInputAsync(string peer, JsonObject args, bool promote)
    {
        var id = RequiredConversation(args);
        var inputId = Text(args, "inputId") ?? throw new RemoteError("bad_request", "缺少消息标识");
        RequireInputSubscription(peer, id);
        var result = new JsonObject();
        await _onUi(async () =>
        {
            RequireInputSubscription(peer, id);
            var item = _composer.PendingInputs(id).FirstOrDefault(i => i.Id == inputId);
            if (item is null || !await _composer.ChangePendingInputAsync(id, inputId, promote))
                throw new RemoteError("resolved", "该消息已送达或无法再调整");
            if (!promote) result["text"] = item.Text;
        }).ConfigureAwait(false);
        return result;
    }

    private void PushAgentSettings(string id)
    {
        if (!HasSubscribers(id)) return;
        var batch = _chat.GetExternalThread(id)?.Batch;
        lock (_gate)
            if (_externalAgents.TryGetValue(id, out var current) && (batch is null || !current.ContainsKey(batch)))
            {
                _externalAgents.Remove(id);
                MarkStateSyncNeeded();
            }
        if (SettingsJson(_composer.DescribeRemoteSettings(id)) is { } settings)
            Push(id, "settings", settings);
    }

    private async Task<JsonObject> AgentPlanAsync(JsonObject args)
    {
        var id = RequiredConversation(args);
        var plan = Bool(args, "plan") ?? throw new RemoteError("bad_request", "缺少计划模式");
        JsonObject? settings = null;
        await _onUi(() =>
        {
            CheckAccess(args);
            if (_chat.ReadStoredConversation(id)?.Provider is not ExternalAgentProvider agent)
                throw new RemoteError("not_found", "对话不存在或 Agent 不可用");
            if (!agent.Features.PlanMode) throw new RemoteError("unsupported", "此引擎不支持计划模式。");
            if (_composer.IsConversationBusy(id))
                throw new RemoteError("busy", "正在回答，请稍后再调整");
            _chat.ApplyAgentState(id, new(PlanMode: plan));
            settings = SettingsJson(_composer.DescribeRemoteSettings(id));
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return new JsonObject { ["settings"] = settings };
    }

    private async Task<JsonObject> BranchAgentAsync(JsonObject args)
    {
        var id = RequiredConversation(args);
        var messageId = RequiredMessage(args);
        ConversationBranch? branch = null;
        await _onUi(async () =>
        {
            CheckAccess(args);
            try { branch = await _composer.BranchAgentFromRemoteAsync(id, messageId); }
            catch (RemoteSendRefusedException ex) { throw new RemoteError(ex.Code, ex.Message); }
            catch (Exception ex) when (ex is InvalidOperationException or ExternalAgentException)
            { throw new RemoteError("agent_branch", ex.Message); }
        }).ConfigureAwait(false);
        if (branch is null) throw new RemoteError("unsupported", "无法从这条消息建立分支");
        ScheduleList(TimeSpan.Zero);
        return new JsonObject { ["conversationId"] = branch.Id, ["title"] = branch.Title };
    }

    // ---- sessions started in the terminal --------------------------------------

    private async Task<JsonObject> AgentSessionsAsync(JsonObject args)
    {
        var sessions = Array.Empty<ExternalAgentSession>() as IReadOnlyList<ExternalAgentSession>;
        await _onUi(async () =>
        {
            CheckAccess(args);
            var (agent, folder) = AgentFolder(args);
            sessions = await ListSessionsAsync(agent, folder);
        }).ConfigureAwait(false);
        return new JsonObject
        {
            ["sessions"] = new JsonArray(sessions.Select(s => (JsonNode)new JsonObject
            {
                ["id"] = s.Id,
                ["title"] = s.Title,
                ["updatedAtMs"] = s.UpdatedAt.ToUnixTimeMilliseconds()
            }).ToArray())
        };
    }

    /// <summary>Makes the session a conversation here; the next message continues it.</summary>
    private async Task<JsonObject> AgentContinueAsync(JsonObject args)
    {
        var sessionId = Text(args, "sessionId") ?? throw new RemoteError("bad_request", "缺少会话标识");
        ConversationBranch? imported = null;
        await _onUi(async () =>
        {
            CheckAccess(args);
            var (agent, folder) = AgentFolder(args);
            var session = (await ListSessionsAsync(agent, folder)).FirstOrDefault(s => s.Id == sessionId)
                          ?? throw new RemoteError("not_found", "会话不存在或已接续");
            try
            {
                CheckAccess(args);
                var project = _chat.Projects!.Find(RegisteredProject(Text(args, "projectId")))!;
                imported = await _chat.ImportAgentSessionAsync(agent, project, session);
            }
            catch (RemoteSendRefusedException ex) { throw new RemoteError(ex.Code, ex.Message); }
            catch (ExternalAgentException ex) { throw new RemoteError("agent_session", ex.Message); }
        }).ConfigureAwait(false);
        ScheduleList(TimeSpan.Zero);
        return new JsonObject { ["conversationId"] = imported!.Id, ["title"] = imported.Title };
    }

    private Task<IReadOnlyList<ExternalAgentSession>> ListSessionsAsync(ExternalAgentProvider agent, string folder) =>
        agent.ListSessionsAsync(folder, _chat.BoundAgentSessions(agent.Id), CancellationToken.None);

    private ExternalAgentProvider Agent(JsonObject args) =>
        _providers.GetById(Text(args, "providerId") ?? string.Empty) as ExternalAgentProvider
        ?? throw new RemoteError("not_found", "Agent 不可用");

    private (ExternalAgentProvider Agent, string Folder) AgentFolder(JsonObject args)
    {
        var id = Text(args, "projectId") ?? string.Empty;
        var folder = _agentProjects.TryGetValue(id, out var known) ? known.Path
            : _chat.Projects?.Find(id) is { IsRemoved: false } project ? project.Path
            : throw new RemoteError("not_found", "项目不存在");
        return (Agent(args), folder);
    }

    // ---- projects the agent knows ----------------------------------------------

    /// <summary>Offered to a phone by name; one becomes a project here only once it is used.</summary>
    private readonly ConcurrentDictionary<string, ExternalAgentProject> _agentProjects = new(StringComparer.Ordinal);

    private async Task<JsonObject> AgentProjectsAsync(JsonObject args)
    {
        IReadOnlyList<ExternalAgentProject> found;
        try { found = await Agent(args).ListProjectsAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is ExternalAgentException or IOException or System.ComponentModel.Win32Exception)
        {
            throw new RemoteError("agent_projects", ex.Message);
        }
        var projects = new JsonArray();
        await _onUi(() =>
        {
            CheckAccess(args);
            foreach (var project in _chat.Projects?.NotYetAdded(found) ?? [])
            {
                var id = "agent:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(project.Path)))[..32];
                _agentProjects[id] = project;
                projects.Add(new JsonObject { ["id"] = id, ["name"] = project.Name });
            }
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return new JsonObject { ["projects"] = projects };
    }

    /// <summary>The id of a project here, adding the one the agent knows if that was picked.</summary>
    private string? RegisteredProject(string? id)
    {
        if (id is null || !_agentProjects.TryGetValue(id, out var known)) return id;
        try { return _chat.Projects!.Add(known.Path, known.Name).Id; }
        catch (InvalidOperationException ex) { throw new RemoteSendRefusedException("unsupported", ex.Message); }
    }

    // ---- external sub-agents ----------------------------------------------

    /// <summary>For each open conversation, the sub-agents its replies recorded, by thread.
    /// Guarded by <see cref="_gate"/>.</summary>
    private readonly Dictionary<string, JsonObject> _externalAgents = new(StringComparer.Ordinal);

    private async Task<ExternalThread?> ExternalThreadAsync(string id)
    {
        ExternalThread? thread = null;
        await _onUi(() =>
        {
            thread = _chat.GetExternalThread(id);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return thread;
    }

    // Opening a long conversation must not wait for the CLI to start. The tasks event
    // also reaches peers that subscribed while the native history was loading.
    private async Task DiscoverExternalAgentsAsync(string id)
    {
        try
        {
            if (await ExternalThreadAsync(id).ConfigureAwait(false) is not { } thread) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var children = await thread.Provider.ListChildrenAsync(thread.SessionId, thread.Folder, timeout.Token).ConfigureAwait(false);
            if (children.Count == 0 || await ExternalThreadAsync(id).ConfigureAwait(false) != thread) return;
            lock (_gate)
            {
                if (!HasSubscribers(id)) return;
                var tracked = _externalAgents.GetValueOrDefault(id);
                if (tracked is not null && !tracked.ContainsKey(thread.Batch)) return;
                var merged = new JsonArray(children.Select(c => c.DeepClone()).ToArray());
                var seed = new JsonObject { [thread.Batch] = merged };
                _externalAgents[id] = tracked?[thread.Batch] is JsonArray live
                    ? ServerSubagents.Merge(seed, new JsonObject { ["batch"] = thread.Batch, ["agents"] = live.DeepClone() })
                    : seed;
            }
            MarkStateSyncNeeded();
        }
        catch (Exception ex) when (ex is ExternalAgentException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            Log($"agent discovery: {ex.Message}");
        }
    }

    private void TrackExternalAgents(string conversationId, IEnumerable<MessageRow> rows, bool live, bool reload = false)
    {
        var recorded = rows.Where(r => r.Meta?.Contains("\"subagents\"", StringComparison.Ordinal) == true).ToList();
        if (recorded.Count == 0 && !reload) return;
        var row = _conversations.Get(conversationId);
        if (!ExternalAgents.IsExternal(row?.ProviderId)) return;
        var batch = ExternalAgents.All.First(a => a.Id == row!.ProviderId).Key + ":"
            + RoleJson.Deserialize<ConversationRoleContext>(row!.RoleContextJson).Agent?.SessionId;
        lock (_gate)
        {
            // A quiet renewal can read just the last message. Keep native-only children
            // until the thread changes, or an unchanged tasks event may never be resent.
            var tracked = _externalAgents.GetValueOrDefault(conversationId);
            if (tracked?.ContainsKey(batch) == false) tracked = null;
            foreach (var message in recorded)
            {
                var meta = JsonNode.Parse(message.Meta!)!;
                if (meta["subagents"]?[batch] is not JsonArray agents) continue;
                if (!live || meta["streaming"] is null)
                    foreach (var agent in agents.OfType<JsonObject>())
                        if (ServerSubagents.Text(agent, "status") == "running") agent["status"] = "stopped";
                tracked = ServerSubagents.Merge(tracked, new JsonObject { ["batch"] = batch, ["agents"] = agents.DeepClone() });
            }
            if (tracked is null) _externalAgents.Remove(conversationId);
            else _externalAgents[conversationId] = tracked;
        }
        if (!reload) MarkStateSyncNeeded();
    }

    /// <summary>The sub-agents of a conversation, each named by its parent and its own thread.</summary>
    private List<JsonObject> ExternalAgentsFor(string conversationId)
    {
        lock (_gate)
            return _externalAgents.TryGetValue(conversationId, out var tracked)
                ? tracked.SelectMany(batch => batch.Value!.AsArray().OfType<JsonObject>()
                    .Select(agent => RemoteTasks.ExternalAgent($"{batch.Key}:{ServerSubagents.Text(agent, "id")}", agent))).ToList()
                : [];
    }

    private string? ExternalAgentStatusOf(string conversationId, string agentId) =>
        ExternalAgentsFor(conversationId).FirstOrDefault(agent => Text(agent, "id") == agentId) is { } agent ? Text(agent, "status") : null;

    private async Task<(JsonArray Items, bool HasEarlier)> ReadExternalAgentAsync(string conversationId, string agentId)
    {
        var thread = await ExternalThreadAsync(conversationId).ConfigureAwait(false);
        if (thread is null || !agentId.StartsWith(thread.Batch + ":", StringComparison.Ordinal))
            throw new RemoteError("not_found", "找不到此对话的子代理");
        try
        {
            var child = agentId[(thread.Batch.Length + 1)..];
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var (messages, status) = await thread.Provider.ReadChildAsync(thread.SessionId, thread.Folder, child, timeout.Token).ConfigureAwait(false);
            if (status is "completed" or "failed" or "interrupted")
            {
                lock (_gate)
                {
                    if (_externalAgents.GetValueOrDefault(conversationId)?[thread.Batch] is JsonArray agents &&
                        agents.OfType<JsonObject>().FirstOrDefault(a => Text(a, "id") == child) is { } snapshot &&
                        Text(snapshot, "status") is "history" or "unknown")
                    {
                        snapshot["status"] = status == "interrupted" ? "stopped" : status;
                        MarkStateSyncNeeded();
                    }
                }
            }
            return RemoteTasks.Activities(ExternalAgentHistoryMessage.Activities(messages));
        }
        catch (Exception ex) when (ex is ExternalAgentException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            throw new RemoteError("agent_history", ex.Message);
        }
    }

    private async Task RefreshExternalAgentAsync(string peer, AgentWatch watch)
    {
        try
        {
            var (items, hasEarlier) = await ReadExternalAgentAsync(watch.ConversationId, watch.AgentId).ConfigureAwait(false);
            lock (_gate)
                if (_agentWatches.TryGetValue(peer, out var active) && ReferenceEquals(active, watch))
                    PushTo(peer, watch.ConversationId, "agent", new JsonObject
                    {
                        ["watch"] = watch.Id, ["agentId"] = watch.AgentId, ["items"] = items,
                        ["reset"] = true, ["hasEarlier"] = hasEarlier
                    });
        }
        catch (RemoteError ex) { Log($"agent history: {ex.Message}"); }
    }
}
