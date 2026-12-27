using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.ViewModels;

/// <summary>One changed file as the approval card and the tool rows show it.</summary>
public sealed class AgentFileChangeViewModel(AgentFileChange change, string? folder)
{
    public string Path { get; } = AgentFileChange.Relative(change.Path, folder);
    public string? OutputPath { get; } = change.Kind == AgentFileChangeKind.Delete
        ? null : AgentFileChange.Relative(change.MovedTo ?? change.Path, folder);
    public bool IsNew { get; } = change.Kind == AgentFileChangeKind.Add;
    public string FileName { get; } = System.IO.Path.GetFileName(change.Path.TrimEnd('/', '\\'));
    public string Diff { get; } = change.Diff.TrimEnd('\n');
    public bool HasDiff => Diff.Length > 0;
    public string AddedText { get; } = $"+{change.Added}";
    public string RemovedText { get; } = $"−{change.Removed}";
    public string? KindText { get; } = change.MovedTo is { } target ? $"移动至 {AgentFileChange.Relative(target, folder)}" : change.Kind switch
    {
        AgentFileChangeKind.Add => "新建",
        AgentFileChangeKind.Delete => "删除",
        _ => null
    };
}

public sealed record AgentFileTotalsViewModel(string Path, int Added, int Removed)
{
    public string FileName => System.IO.Path.GetFileName(Path.TrimEnd('/', '\\'));
    public string AddedText => $"+{Added}";
    public string RemovedText => $"−{Removed}";
}

/// <summary>
/// The approval the visible conversation is waiting for. It takes the place of the input
/// box: nothing the user types there could reach the agent before this is answered.
/// </summary>
public sealed partial class AgentApprovalCardViewModel : ObservableObject
{
    private readonly AgentApprovalService? _service;
    private readonly Action<Action> _dispatch;
    private string? _conversationId;
    private AgentApprovalRequest? _request;

    public AgentApprovalCardViewModel(AgentApprovalService? service, Action<Action>? dispatch = null)
    {
        _service = service;
        _dispatch = dispatch ?? (action => action());
        if (service is not null) service.Changed += id => _dispatch(() =>
        {
            if (id == _conversationId) Refresh();
            PendingChanged?.Invoke(id);
        });
    }

    /// <summary>Raised on the UI thread when approvals of any conversation came or went.</summary>
    public event Action<string>? PendingChanged;

    /// <summary>Raised on the UI thread after the card appeared or went away.</summary>
    public event Action? StateChanged;

    public bool HasPending(string conversationId) => _service?.Pending(conversationId).Count > 0;

    public bool IsVisible => _request is not null;
    public bool IsPlan => _request?.Kind == AgentApprovalKind.Plan;
    public bool IsAction => _request is { Kind: not AgentApprovalKind.Plan };

    public string Title => _request switch
    {
        null => string.Empty,
        { Kind: AgentApprovalKind.Command } => "运行命令",
        { Kind: AgentApprovalKind.FileChange, Changes: { Count: > 1 } changes } => $"修改 {changes.Count} 个文件",
        { Kind: AgentApprovalKind.FileChange } => "修改文件",
        { Kind: AgentApprovalKind.Plan } => "执行计划",
        { ToolName: { Length: > 0 } tool } => tool,
        _ => "使用工具"
    };

    public string? Command => _request?.Command;
    public bool HasCommand => !string.IsNullOrEmpty(Command);
    public string? Reason => _request?.Reason;
    public bool HasReason => !string.IsNullOrWhiteSpace(Reason);
    public string? WorkingDirectory => HasCommand ? _request?.WorkingDirectory : null;
    public bool HasWorkingDirectory => !string.IsNullOrEmpty(WorkingDirectory);
    public string? Arguments => _request?.ArgumentsJson;
    public bool HasArguments => !string.IsNullOrEmpty(Arguments);
    public IReadOnlyList<AgentFileChangeViewModel> Changes { get; private set; } = [];
    public bool HasChanges => Changes.Count > 0;
    public string? SessionGrantLabel => _request?.SessionGrantLabel;
    public bool HasSessionGrant => SessionGrantLabel is not null;
    public string QueueText { get; private set; } = string.Empty;

    /// <summary>The note field is open: the denial says what to do instead.</summary>
    [ObservableProperty] private bool _isNoteOpen;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendNoteCommand))]
    private string _note = string.Empty;

    public string NotePlaceholder => IsPlan ? "说明需要调整的内容" : "说明拒绝原因或替代做法";

    public void ShowConversation(string? conversationId)
    {
        _conversationId = conversationId;
        Refresh();
    }

    private void Refresh()
    {
        var pending = _service?.Pending(_conversationId) ?? [];
        var next = pending.Count > 0 ? pending[0] : null;
        QueueText = pending.Count > 1 ? $"另有 {pending.Count - 1} 项待审批" : string.Empty;
        OnPropertyChanged(nameof(QueueText));
        if (next?.Id == _request?.Id) return;

        _request = next;
        Changes = next?.Changes?.Select(c => new AgentFileChangeViewModel(c, next.WorkingDirectory)).ToArray() ?? [];
        IsNoteOpen = false;
        Note = string.Empty;
        OnPropertyChanged(string.Empty);
        StateChanged?.Invoke();
    }

    private void Answer(AgentApprovalDecision decision, string? note = null)
    {
        if (_request is { } request) _service?.Answer(request.Id, new(decision, note));
    }

    [RelayCommand]
    private void AllowOnce() => Answer(AgentApprovalDecision.AllowOnce);

    [RelayCommand]
    private void AllowSession() => Answer(AgentApprovalDecision.AllowSession);

    [RelayCommand]
    private void Deny() => Answer(AgentApprovalDecision.Deny);

    [RelayCommand]
    private void ApprovePlan() => Answer(AgentApprovalDecision.ApprovePlan);

    [RelayCommand]
    private void ApprovePlanAutoReview() => Answer(AgentApprovalDecision.ApprovePlanAutoReview);

    [RelayCommand]
    private void ToggleNote() => IsNoteOpen = !IsNoteOpen;

    private bool CanSendNote() => !string.IsNullOrWhiteSpace(Note);

    [RelayCommand(CanExecute = nameof(CanSendNote))]
    private void SendNote() => Answer(AgentApprovalDecision.Deny, Note.Trim());
}
