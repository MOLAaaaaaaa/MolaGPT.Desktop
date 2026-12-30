using CommunityToolkit.Mvvm.ComponentModel;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Chat.Tools.PythonExecution;
using MolaGPT.Core.Models;

namespace MolaGPT.ViewModels;

/// <summary>A session started in the terminal, listed for the project it ran in.</summary>
public sealed record AgentSessionItem(ExternalAgentSession Session)
{
    public string Title => Session.Title;
    public string TimeText => Session.UpdatedAt.LocalDateTime.ToString("MM-dd HH:mm");
}

public sealed record AgentModelItem(ProviderModel Model, string Label, string? Alias);

/// <summary>What the input area offers while the conversation runs on Claude Code or Codex.</summary>
public sealed partial class ComposerViewModel
{
    /// <summary>Takes the place of the input box while the agent waits for an approval.</summary>
    public AgentApprovalCardViewModel Approvals { get; }

    private ExternalAgentProvider? ActiveAgent => _chat.ActiveProvider as ExternalAgentProvider;

    private ExternalAgentState? AgentState => _chat.IsExternalAgent ? _chat.RoleContext.Agent ?? new() : null;

    [ObservableProperty] private IReadOnlyList<ExternalAgentProject> _agentProjects = [];

    public async Task RefreshAgentProjectsAsync()
    {
        AgentProjects = [];
        if (ActiveAgent is not { } agent || !CanChooseProject || _chat.Projects is not { } local) return;
        var projects = await agent.ListProjectsAsync(CancellationToken.None);
        if (ActiveAgent != agent || !CanChooseProject) return;
        AgentProjects = local.NotYetAdded(projects);
    }

    /// <summary>The models of the agent itself. The model picker lists the agent only.</summary>
    public IEnumerable<AgentModelItem> AgentModels
    {
        get
        {
            if (ActiveAgent is not { } agent) yield break;
            foreach (var model in agent.Models)
            {
                if (agent.Agent == ExternalAgentKind.ClaudeCode
                    && model.DisplayName.Split(" · ", 2) is [var alias, var label]
                    && alias.Equals(model.Id, StringComparison.OrdinalIgnoreCase))
                    yield return new(model, label, alias);
                else yield return new(model, model.DisplayName, null);
            }
        }
    }

    public ProviderModel? AgentModel
    {
        get => _chat.IsExternalAgent && _chat.ActiveModel is { } model && model.Id != ExternalAgents.DefaultModelId ? model : null;
        set
        {
            if (value is null || ActiveAgent is not { } agent || value == _chat.ActiveModel) return;
            _chat.ApplyModelChoice(agent, value);
            _chat.SaveActiveModel();
        }
    }

    /// <summary>The agent proposes a plan first and changes nothing until it is approved.</summary>
    public bool PlanAvailable => ActiveAgent?.Features.PlanMode == true;
    public bool IsPlanMode
    {
        get => PlanAvailable && AgentState?.PlanMode == true;
        set
        {
            if (PlanAvailable && value != IsPlanMode)
                _chat.ApplyAgentState(_chat.ConversationId, new(PlanMode: value));
        }
    }

    public string ApprovalModeManualHint => ActiveAgent?.ManualHint ?? "写入文件、访问工作目录外路径及浏览器操作需确认";
    public string ApprovalModeAutoHint => ActiveAgent is { } agent
        ? $"由 {agent.DisplayName} 自动审查操作，存在风险时转为人工确认" : "将自主审批命令安全性，如发现不安全之处将会暂停操作";
    public string ApprovalModeFullHint => ActiveAgent?.FullHint ?? "常规操作将直接执行，高风险操作仍需确认";

    /// <summary>Also brings the mode into a turn that is running.</summary>
    internal void SetAgentApprovalMode(string? conversationId, ExternalAgentProvider agent, ToolPermissionMode mode)
    {
        if (conversationId is not null && _chat.ConversationRepo?.Get(conversationId) is { } row)
            mode = Core.Chat.Agents.AgentDispatch.Limit(mode, DispatchCeiling(row));
        mode = agent.Normalize(mode);
        _chat.ApplyAgentState(conversationId, new(ApprovalMode: mode));
        if (conversationId is not null) _ = agent.ApplyModeAsync(conversationId, mode);
    }

    private ExternalAgentTurnOptions BuildAgentTurn(string conversationId)
    {
        var state = SubjectRoleContext.Agent ?? new();
        var workspace = PythonExecutionTool.GetSessionDirectory(conversationId);
        var folder = SubjectProject?.Path ?? Directory.CreateDirectory(workspace).FullName;
        return new(folder, state.SessionId, state.ApprovalMode, state.PlanMode, workspace, state.PendingFork);
    }

    /// <summary>Show the effort this conversation was left with. The levels are known only
    /// once the agent has been looked up; until then its choice stands untouched.</summary>
    private void RestoreAgentOptions()
    {
        RaiseAgentStateChanged();
        if (AvailableEffortLevels is not { Count: > 0 } levels) return;
        ReasoningEffort = AgentState?.ReasoningEffort is { } kept && levels.Contains(kept) ? kept
            : _chat.ActiveModel?.ThinkingConfig?.DefaultEffort ?? levels[0];
    }

    /// <summary>Sessions of this agent in the project that no conversation continues yet,
    /// offered while the conversation is still empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAgentSessions))]
    private IReadOnlyList<AgentSessionItem> _agentSessions = [];
    public bool HasAgentSessions => AgentSessions.Count > 0;

    [ObservableProperty] private string? _agentSessionsError;
    private (string Agent, string Project)? _agentSessionsFor;

    private async void LoadAgentSessions()
    {
        (string, string)? wanted = ActiveAgent is { Features.TerminalSessions: true } agent && _chat.ConversationId is null && _chat.ActiveProject is { } project
            ? (agent.Id, project.Id) : null;
        if (wanted == _agentSessionsFor) return;
        _agentSessionsFor = wanted;
        AgentSessions = [];
        AgentSessionsError = null;
        if (wanted is null) return;
        try
        {
            var found = await ActiveAgent!.ListSessionsAsync(
                _chat.ActiveProject!.Path, _chat.BoundAgentSessions(ActiveAgent.Id), CancellationToken.None);
            if (_agentSessionsFor == wanted) AgentSessions = found.Select(s => new AgentSessionItem(s)).ToArray();
        }
        catch (Exception ex)
        {
            if (_agentSessionsFor == wanted) AgentSessionsError = $"终端会话读取失败：{ex.Message}";
        }
    }

    private void RaiseAgentStateChanged()
    {
        LoadAgentSessions();
        OnPropertyChanged(nameof(AgentModels));
        OnPropertyChanged(nameof(AgentModel));
        OnPropertyChanged(nameof(PlanAvailable));
        OnPropertyChanged(nameof(IsPlanMode));
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        RaiseApprovalModeChanged();
        SendCommand.NotifyCanExecuteChanged();
    }
}
