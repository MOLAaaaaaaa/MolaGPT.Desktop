using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Models;
using MolaGPT.Presentation;
using MolaGPT.Storage;

namespace MolaGPT.ViewModels;

public sealed partial class ChatViewModel
{
    /// <summary>The conversation on screen runs on Claude Code or Codex.</summary>
    public event Action<string>? AgentSettingsChanged;

    internal event Action? AgentCapabilitiesChanged;

    internal void NotifyAgentSettingsChanged(string id) => AgentSettingsChanged?.Invoke(id);

    public bool IsExternalAgent => ActiveProvider?.Kind == ProviderKind.ExternalAgent;

    public bool CanBranch => CanEditHistory || (ActiveProvider is ExternalAgentProvider { Features.ForkFromMessage: true } && !IsStreaming && !IsConversationLoading
        && RoleContext.Agent?.SessionId is not null);

    /// <summary>What a reply is signed with: the agent, and its model once that is known.</summary>
    public static string? MessageModelLabel(IChatProvider? provider, ProviderModel? model) =>
        provider?.Kind != ProviderKind.ExternalAgent ? model?.DisplayName
        : model is null || model.Id == ExternalAgents.DefaultModelId ? provider.DisplayName
        : $"{provider.DisplayName} · {model.DisplayName}";

    /// <summary>Record a change to the agent state of a conversation, on screen or not.
    /// A null id is the draft on screen.</summary>
    public void ApplyAgentState(string? conversationId, ExternalAgentStateDelta change)
    {
        if (ConversationId == conversationId)
        {
            var switched = change.SessionId is not null && change.SessionId != RoleContext.Agent?.SessionId;
            Apply(RoleContext);
            if (switched && ActiveProvider is ExternalAgentProvider)
            {
                _externalChildren = [];
                RefreshServerSubagents();
            }
            SaveRoleContext(RoleContext);
            if (change.SessionId is not null) OnPropertyChanged(nameof(CanBranch));
            if (conversationId is not null) AgentSettingsChanged?.Invoke(conversationId);
            return;
        }
        if (_conversationRepo?.Get(conversationId ?? "") is not { } row) return;
        var context = RoleJson.Deserialize<ConversationRoleContext>(row.RoleContextJson);
        Apply(context);
        _conversationRepo.Upsert(row with { RoleContextJson = RoleJson.Serialize(context) });
        AgentSettingsChanged?.Invoke(conversationId!);

        void Apply(ConversationRoleContext target)
        {
            var state = target.Agent ??= new();
            if (change.SessionId is not null)
            {
                state.SessionId = change.SessionId;
                state.PendingFork = change.PendingFork;
            }
            state.ApprovalMode = change.ApprovalMode ?? state.ApprovalMode;
            state.PlanMode = change.PlanMode ?? state.PlanMode;
            state.ReasoningEffort = change.ReasoningEffort ?? state.ReasoningEffort;
        }
    }

    /// <summary>Sessions of the agent that a conversation here already continues.</summary>
    public IReadOnlySet<string> BoundAgentSessions(string providerId) =>
        _conversationRepo?.ListActive()
            .Where(row => row.ProviderId == providerId)
            .Select(row => RoleJson.Deserialize<ConversationRoleContext>(row.RoleContextJson).Agent?.SessionId)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal) ?? [];

    /// <summary>
    /// A conversation that carries on a session started in the terminal: the messages it
    /// has so far, bound to the session itself, so the next message continues it there.
    /// </summary>
    public async Task<ConversationBranch?> ImportAgentSessionAsync(
        ExternalAgentProvider agent, ProjectItemViewModel project, ExternalAgentSession session, CancellationToken ct = default)
    {
        if (_conversationRepo is null) return null;
        var history = await agent.ReadSessionAsync(project.Path, session.Id, ct).ConfigureAwait(true);
        var id = ComposerViewModel.CreateWebCompatibleConversationId();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var row = new ConversationRow
        {
            Id = id,
            Title = ConversationTitleText.GenerateTitle(session.Title),
            ModelId = agent.Models[0].Id,
            ProviderId = agent.Id,
            CreatedAt = now,
            UpdatedAt = now,
            RoleContextJson = RoleJson.Serialize(new ConversationRoleContext { Agent = new() { SessionId = session.Id } }),
            ProjectId = project.Id
        };

        // Messages are ordered by their time, which the session may leave out or repeat.
        var at = 0L;
        var messages = new List<MessageRow>(history.Count);
        foreach (var item in history)
        {
            at = Math.Max(at + 1, (item.CreatedAt ?? session.UpdatedAt).ToUnixTimeMilliseconds());
            var message = new MessageViewModel(item.Role, item.Text, DateTimeOffset.FromUnixTimeMilliseconds(at));
            if (item.Role == ChatMessage.RoleAssistant)
            {
                message.AgentMessageId = item.AgentMessageId;
                message.ModelLabel = agent.DisplayName;
                message.ProviderLabel = agent.DisplayName;
                foreach (var tool in item.Tools) message.ApplyToolDelta(tool);
                if (!string.IsNullOrWhiteSpace(item.Thinking))
                {
                    message.Thinking = item.Thinking;
                    message.RestoreThinkingSegments([new ThinkingSegmentDelta(item.Thinking, 0)]);
                }
                message.RestoreTurnTiming(null, null);
            }
            messages.Add(new MessageRow(Guid.NewGuid().ToString("N"), id, item.Role, item.Text, BuildMessageMeta(message), at));
            message.Dispose();
        }
        _conversationRepo.CreateWithMessages(row, messages, session.Id);
        ConversationTouched?.Invoke(this, new ConversationTouchedEventArgs(id, row.Title, DateTimeOffset.UtcNow, agent.Id, agent.DisplayName));
        return new ConversationBranch(id, row.Title, agent.Id, agent.DisplayName, null);
    }
}
