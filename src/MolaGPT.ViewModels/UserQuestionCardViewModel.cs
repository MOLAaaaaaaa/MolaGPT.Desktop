using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Chat.Tools;

namespace MolaGPT.ViewModels;

public sealed class UserQuestionOptionViewModel : ObservableObject
{
    private readonly UserQuestionCardViewModel _owner;
    private bool _isSelected;

    internal UserQuestionOptionViewModel(
        UserQuestionCardViewModel owner, UserQuestionOption option, bool selected, string groupName, int index)
    {
        _owner = owner;
        Shortcut = index < 9 ? (index + 1).ToString() : null;
        Id = option.Id;
        Label = option.Label;
        Description = option.Description;
        IsRecommended = option.Recommended;
        GroupName = groupName;
        _isSelected = selected;
    }

    public string? Shortcut { get; }
    public string Id { get; }
    public string Label { get; }
    public string? Description { get; }
    public bool IsRecommended { get; }
    public string GroupName { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value)) _owner.OnOptionSelectionChanged(this);
        }
    }
}

/// <summary>Local presentation and independent draft state for the single pending
/// question group of the visible conversation. Drafts never enter the request,
/// remote protocol or persistence: only a complete explicit submission crosses
/// the one service boundary. Switching conversations keeps local drafts; resolving
/// a request (from any client or the deadline) discards them so history cannot be
/// answered again.</summary>
public sealed partial class UserQuestionCardViewModel : ObservableObject
{
    private enum QuestionMode { Answered, Skipped, Delegated }

    private sealed class QuestionDraft
    {
        public QuestionMode Mode = QuestionMode.Answered;
        public HashSet<string> Selected = new(StringComparer.Ordinal);
        public bool OtherExpanded;
        public string Custom = string.Empty;
    }

    private sealed class GroupDraft
    {
        public int Index;
        public readonly Dictionary<string, QuestionDraft> Questions = new(StringComparer.Ordinal);
    }

    private readonly UserQuestionService? _service;
    private sealed record ChatQuestion(string RunId, PendingUserQuestionSet Pending,
        Func<string, IReadOnlyList<UserQuestionAnswerInput>, Task> Send);
    private readonly Dictionary<string, ChatQuestion> _chatQuestions = new();

    internal void SetChatQuestion(string conversation, string runId, PendingUserQuestionSet? pending,
        Func<string, IReadOnlyList<UserQuestionAnswerInput>, Task>? send = null)
    {
        Dispatch(() =>
        {
            _chatQuestions.TryGetValue(conversation, out var old);
            if (pending is null && old?.RunId != runId) return;
            if (old?.Pending.RequestId == pending?.RequestId) return;
            if (old is not null) _drafts.Remove(old.Pending.RequestId);
            if (pending is null) _chatQuestions.Remove(conversation);
            else _chatQuestions[conversation] = new(runId, pending, send!);
            if (_conversationId == conversation) ShowConversation(conversation);
            PendingChanged?.Invoke(conversation);
        });
    }

    /// <summary>Raised on the UI thread when any conversation, open or not, starts
    /// or stops waiting for an answer. Covers both Chat and Work questions.</summary>
    public event Action<string>? PendingChanged;

    public bool HasPending(string conversationId) => PendingFor(conversationId) is not null;

    private PendingUserQuestionSet? PendingFor(string? id) =>
        id is not null && _chatQuestions.TryGetValue(id, out var chat) ? chat.Pending : _service?.GetPending(id);

    private readonly Action<Action> _dispatch;
    private readonly ITimer _timer;
    private long _phoneNoticeUntil;
    private readonly Dictionary<string, GroupDraft> _drafts = new(StringComparer.Ordinal);
    private string? _conversationId;
    private PendingUserQuestionSet? _pending;
    private UserQuestion? _current;
    private GroupDraft? _draft;
    private bool _loading;
    private bool _syncingSelections;

    /// <summary>Raised on the UI thread after the card has changed visibility or
    /// input eligibility, so the composer can refresh its send/inject commands.</summary>
    public event Action? StateChanged;

    public UserQuestionCardViewModel(UserQuestionService? service, Action<Action>? dispatch = null,
        TimeProvider? uiClock = null, Func<string>? agentName = null)
    {
        _service = service;
        _agentName = agentName;
        var sync = SynchronizationContext.Current;
        _dispatch = dispatch ?? (action =>
        {
            if (sync is not null) sync.Post(_ => action(), null);
            else action();
        });
        _timer = (uiClock ?? TimeProvider.System).CreateTimer(_ => Dispatch(UpdateCountdown), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        if (service is not null) service.Changed += OnServiceChanged;
    }

    // Populate only the active template: a hidden radio group must not uncheck multi-select choices.
    public IReadOnlyList<UserQuestionOptionViewModel> Options { get; private set; } = [];
    public IReadOnlyList<UserQuestionOptionViewModel>? SingleOptions => IsCurrentSingleSelect ? Options : null;
    public IReadOnlyList<UserQuestionOptionViewModel>? MultipleOptions => IsCurrentMultiSelect ? Options : null;
    public bool ShowPhoneNotice => _phoneNoticeUntil != 0;

    [ObservableProperty] private bool _isVisible;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasHeader))] private string _headerText = string.Empty;
    [ObservableProperty] private string _questionText = string.Empty;
    public bool HasHeader => !string.IsNullOrWhiteSpace(HeaderText);
    [ObservableProperty] private string _progressText = string.Empty;
    [ObservableProperty] private string _countdownText = string.Empty;
    [ObservableProperty] private bool _isCountdownWarning;
    [ObservableProperty] private bool _isCountdownCritical;
    [ObservableProperty] private bool _showCustomInput;
    [ObservableProperty] private bool _showOtherButton;
    private readonly Func<string>? _agentName;
    [ObservableProperty] private string _delegateLabel = "交给 MolaGPT 决定";
    [ObservableProperty] private string _timeoutLabel = string.Empty;
    [ObservableProperty] private string _customPlaceholder = "其他（可填写自己的回答）";
    [ObservableProperty] private bool _isCurrentMultiSelect;
    [ObservableProperty] private bool _isCurrentTextOnly;
    [ObservableProperty] private bool _isCurrentSingleSelect;
    [ObservableProperty] private bool _isCurrentAnswered = true;
    [ObservableProperty] private bool _isCurrentSkipped;
    [ObservableProperty] private bool _isCurrentDelegated;
    [ObservableProperty] private bool _isLastQuestion;
    [ObservableProperty] private bool _isInteractionEnabled;
    [ObservableProperty] private bool _hasPreviousQuestion;
    [ObservableProperty] private string _selectionLabel = string.Empty;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasError))] private string? _errorText;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    [ObservableProperty] private string _customText = string.Empty;
    [ObservableProperty] private bool _isSubmitting;
    private bool CanGoPrevious() => IsVisible && IsInteractionEnabled && _draft is { Index: > 0 };
    private bool CanGoNext() => IsVisible && IsInteractionEnabled && !IsLastQuestion
        && _current is { } question && _draft is { } group && IsComplete(question, DraftFor(group, question.Id));
    private bool CanSubmitNow() => IsVisible && !IsSubmitting && IsInteractionEnabled && _pending is { } p && _draft is { } d
        && d.Index == p.Questions.Count - 1 && p.Questions.All(q => IsComplete(q, DraftFor(d, q.Id)));

    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void Previous()
    {
        if (!CanGoPrevious()) return;
        var group = _draft!;
        group.Index--;
        ErrorText = null;
        LoadCurrent();
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void Next()
    {
        if (!CanGoNext()) return;
        _draft!.Index++;
        ErrorText = null;
        LoadCurrent();
    }

    [RelayCommand]
    private void ExpandOther()
    {
        if (!IsInteractionEnabled || _current is null || _draft is null) return;
        var draft = DraftFor(_draft, _current.Id);
        if (draft.Mode != QuestionMode.Answered)
        {
            draft.Selected.Clear();
            draft.Custom = string.Empty;
            draft.Mode = QuestionMode.Answered;
            draft.OtherExpanded = false;
        }
        draft.OtherExpanded = !draft.OtherExpanded;
        if (!draft.OtherExpanded) draft.Custom = string.Empty;
        else if (!_current.MultiSelect) draft.Selected.Clear();
        LoadCurrent();
    }

    [RelayCommand]
    private void SkipMode() => SetMode(QuestionMode.Skipped);
    [RelayCommand]
    private void DelegateMode() => SetMode(QuestionMode.Delegated);

    private void SetMode(QuestionMode mode)
    {
        if (!IsInteractionEnabled || IsSubmitting || _current is null || _draft is null) return;
        var draft = DraftFor(_draft, _current.Id);
        // Toggling the active action restores the saved answer. A fresh edit replaces it.
        draft.Mode = draft.Mode == mode ? QuestionMode.Answered : mode;
        LoadCurrent();
    }

    [RelayCommand(CanExecute = nameof(CanSubmitNow))]
    private async Task SubmitAsync()
    {
        if (!CanSubmitNow() || _pending is not { } pending || _draft is not { } group) return;
        var answers = new List<UserQuestionAnswerInput>(pending.Questions.Count);
        foreach (var question in pending.Questions)
        {
            var draft = DraftFor(group, question.Id);
            if (!IsComplete(question, draft))
            {
                ErrorText = "请回答或跳过剩余问题。";
                RefreshCommands();
                return;
            }
            var custom = draft.Custom.Trim();
            var selected = question.Options.Where(option => draft.Selected.Contains(option.Id))
                .Select(option => option.Id).ToList();
            answers.Add(new(question.Id, draft.Mode switch
            {
                QuestionMode.Skipped => UserQuestionAnswerStatus.Skipped,
                QuestionMode.Delegated => UserQuestionAnswerStatus.Delegated,
                _ => UserQuestionAnswerStatus.Answered
            }, draft.Mode == QuestionMode.Answered ? selected : [], draft.Mode == QuestionMode.Answered && custom.Length > 0 ? custom : null));
        }

        IsSubmitting = true;
        IsInteractionEnabled = false;
        ErrorText = null;
        RefreshCommands();
        try
        {
            if (_chatQuestions.TryGetValue(pending.ConversationId, out var chat) && chat.Pending.RequestId == pending.RequestId)
            {
                await chat.Send(pending.RequestId, answers);
                if (_chatQuestions.GetValueOrDefault(pending.ConversationId) == chat)
                    SetChatQuestion(pending.ConversationId, chat.RunId, null);
                return;
            }
            if (_service is null) return;
            var outcome = _service.Submit(pending.ConversationId, pending.RequestId, answers, UserQuestionSource.Desktop);
            if (outcome.Kind == UserQuestionSubmitKind.Invalid)
            {
                ErrorText = outcome.Error ?? "请补全回答后再提交。";
            }
            // If another client won, its queued resolution owns the dismissal
            // and the source-specific notice. Do not discard its request id here.
            else if (outcome.Resolution is not null)
            {
                _drafts.Remove(pending.RequestId);
                HideIfSame(pending.RequestId);
            }
        }
        catch (Exception)
        {
            if (_pending?.RequestId == pending.RequestId) ErrorText = "提交失败，回答已保留。请重试。";
        }
        finally
        {
            IsSubmitting = false;
            if (IsVisible) { IsInteractionEnabled = true; UpdateCountdown(); }
            RefreshCommands();
        }
    }

    private void OnServiceChanged(UserQuestionChange change) => Dispatch(() =>
    {
        ApplyChange(change);
        PendingChanged?.Invoke(change.ConversationId);
    });

    private void Dispatch(Action action) => _dispatch(action);

    private void ApplyChange(UserQuestionChange change)
    {
        if (change.Resolution is { } resolution) _drafts.Remove(resolution.RequestId);
        if (!string.Equals(change.ConversationId, _conversationId, StringComparison.Ordinal))
        {
            StateChanged?.Invoke();
            return;
        }
        // Events are dispatched asynchronously to the UI. Read the coordinator's
        // current state so a delayed old resolution can never hide a new group
        // and a stale question event cannot bring a resolved one back.
        var pending = PendingFor(_conversationId);
        if (pending is not null) ShowPending(pending);
        else
        {
            if (change.Resolution is { Reason: "submitted", Source: "phone" } phone
                && phone.RequestId == _pending?.RequestId)
                _phoneNoticeUntil = _service!.UtcNowMs + 3000;
            HidePending();
        }
    }

    /// <summary>Called on the UI thread when the active conversation changes.</summary>
    public void ShowConversation(string? conversationId)
    {
        if (conversationId != _conversationId && ShowPhoneNotice)
        {
            _phoneNoticeUntil = 0;
            StateChanged?.Invoke();
        }
        _conversationId = conversationId;
        var pending = PendingFor(conversationId);
        if (pending is not null) ShowPending(pending);
        else HidePending();
    }

    private void ShowPending(PendingUserQuestionSet pending)
    {
        if (!_drafts.TryGetValue(pending.RequestId, out var group))
        {
            group = new GroupDraft();
            foreach (var question in pending.Questions) group.Questions[question.Id] = new QuestionDraft();
            _drafts[pending.RequestId] = group;
        }
        _phoneNoticeUntil = 0;
        _pending = pending;
        _draft = group;
        IsVisible = true;
        LoadCurrent();
        StateChanged?.Invoke();
    }

    private void HidePending()
    {
        if (!IsVisible && _pending is null) return;
        _pending = null;
        _draft = null;
        _current = null;
        IsVisible = false;
        IsInteractionEnabled = false;
        IsSubmitting = false;
        ErrorText = null;
        SetOptions([]);
        CustomText = string.Empty;
        QuestionText = HeaderText = string.Empty;
        UpdateCountdown();
        RefreshCommands();
        StateChanged?.Invoke();
    }

    private void HideIfSame(string requestId)
    {
        if (_pending?.RequestId == requestId) HidePending();
    }

    public bool HasOptions => Options.Count > 0;

    private void SetOptions(IReadOnlyList<UserQuestionOptionViewModel> items)
    {
        Options = items;
        OnPropertyChanged(nameof(Options));
        OnPropertyChanged(nameof(SingleOptions));
        OnPropertyChanged(nameof(MultipleOptions));
        OnPropertyChanged(nameof(HasOptions));
    }

    internal void RefreshDelegateLabel()
    {
        if (_pending is not { } pending) return;
        DelegateLabel = $"交给 {_agentName?.Invoke() ?? "MolaGPT"} 决定";
        TimeoutLabel = pending.TimeoutPolicy == UserQuestionTimeoutPolicy.Skipped
            ? "超时后跳过" : "超时后" + DelegateLabel;
    }

    private void LoadCurrent()
    {
        if (_pending is not { } pending || _draft is not { } group) return;
        group.Index = Math.Clamp(group.Index, 0, pending.Questions.Count - 1);
        var question = pending.Questions[group.Index];
        var draft = DraftFor(group, question.Id);
        _current = question;
        _loading = true;
        try
        {
            IsCurrentTextOnly = question.Options.Count == 0;
            IsCurrentMultiSelect = question.MultiSelect && !IsCurrentTextOnly;
            IsCurrentSingleSelect = !question.MultiSelect && !IsCurrentTextOnly;
            var answering = draft.Mode == QuestionMode.Answered;
            SetOptions(question.Options.Select((option, index) => new UserQuestionOptionViewModel(this, option,
                answering && draft.Selected.Contains(option.Id), $"uq_{pending.RequestId}_{question.Id}", index)).ToArray());
            CustomText = answering ? draft.Custom : string.Empty;
        }
        finally { _loading = false; }
        CustomPlaceholder = IsCurrentTextOnly ? "输入你的回答…" : "输入其他答案…";
        HeaderText = question.Header ?? string.Empty;
        QuestionText = question.Question;
        HasPreviousQuestion = group.Index > 0;
        ProgressText = pending.Questions.Count > 1 ? $"{group.Index + 1} / {pending.Questions.Count}" : string.Empty;
        SelectionLabel = IsCurrentTextOnly ? "文字回答" : IsCurrentMultiSelect ? "可多选" : "单选";
        RefreshDelegateLabel();
        IsLastQuestion = group.Index == pending.Questions.Count - 1;
        ErrorText = null;
        RefreshState();
        UpdateCountdown();
    }

    private static QuestionDraft DraftFor(GroupDraft group, string questionId) =>
        group.Questions.TryGetValue(questionId, out var draft) ? draft : group.Questions[questionId] = new();

    internal void OnOptionSelectionChanged(UserQuestionOptionViewModel option)
    {
        if (_loading || _syncingSelections || _current is not { } question || _draft is null || !Options.Contains(option)) return;
        _syncingSelections = true;
        try
        {
            var draft = DraftFor(_draft, question.Id);
            if (option.IsSelected && (!question.MultiSelect || draft.Mode != QuestionMode.Answered))
            {
                if (!question.MultiSelect)
                    foreach (var other in Options.Where(other => !ReferenceEquals(other, option)))
                        other.IsSelected = false;
                draft.OtherExpanded = false;
                draft.Custom = string.Empty;
                _loading = true;
                try { CustomText = string.Empty; } finally { _loading = false; }
            }
            draft.Selected = Options.Where(item => item.IsSelected).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            if (option.IsSelected) draft.Mode = QuestionMode.Answered;
        }
        finally { _syncingSelections = false; }
        ErrorText = null;
        RefreshState();
    }

    partial void OnCustomTextChanged(string value)
    {
        if (_loading || _current is not { } question || _draft is null) return;
        value ??= string.Empty;
        var draft = DraftFor(_draft, question.Id);
        draft.Custom = value;
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (draft.Mode != QuestionMode.Answered) draft.Selected.Clear();
            draft.Mode = QuestionMode.Answered;
            draft.OtherExpanded = true;
            if (!question.MultiSelect && Options.Any(option => option.IsSelected))
            {
                _syncingSelections = true;
                try { foreach (var option in Options) option.IsSelected = false; }
                finally { _syncingSelections = false; }
                draft.Selected.Clear();
            }
        }
        ErrorText = null;
        RefreshState();
    }

    private static bool IsComplete(UserQuestion question, QuestionDraft draft)
    {
        if (draft.Mode != QuestionMode.Answered) return true;
        var hasCustom = !string.IsNullOrWhiteSpace(draft.Custom);
        var selected = question.Options.Count(option => draft.Selected.Contains(option.Id));
        if (question.Options.Count == 0) return hasCustom && selected == 0;
        if (draft.OtherExpanded && !hasCustom) return false;
        if (question.MultiSelect) return selected > 0 || hasCustom;
        return (selected == 1 && !hasCustom) || (selected == 0 && hasCustom);
    }

    private void RefreshState()
    {
        if (_draft is not { } group || _current is not { } question) return;
        var draft = DraftFor(group, question.Id);
        IsCurrentAnswered = draft.Mode == QuestionMode.Answered;
        IsCurrentSkipped = draft.Mode == QuestionMode.Skipped;
        IsCurrentDelegated = draft.Mode == QuestionMode.Delegated;
        ShowCustomInput = IsCurrentAnswered && (IsCurrentTextOnly || draft.OtherExpanded);
        ShowOtherButton = HasOptions;
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
        SubmitCommand.NotifyCanExecuteChanged();
    }

    private void UpdateCountdown()
    {
        var now = _service?.UtcNowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!IsVisible || _pending is not { } pending)
        {
            if (ShowPhoneNotice && now >= _phoneNoticeUntil)
            {
                _phoneNoticeUntil = 0;
                StateChanged?.Invoke();
            }
            _timer.Change(ShowPhoneNotice ? TimeSpan.FromMilliseconds(_phoneNoticeUntil - now) : Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            return;
        }
        var remaining = Math.Max(0, pending.DeadlineAtMs - now);
        IsCountdownWarning = remaining is > 15_000 and <= 60_000;
        IsCountdownCritical = remaining <= 15_000;
        // This clock only refreshes text. The service remains the sole deadline arbiter.
        _timer.Change(remaining > 0 ? TimeSpan.FromMilliseconds((remaining - 1) % 1000 + 1) : Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        if (remaining > 0)
        {
            var seconds = (int)Math.Min(int.MaxValue, (remaining + 999) / 1000);
            CountdownText = $"{(seconds / 60):00}:{(seconds % 60):00}";
        }
        else CountdownText = "已超时";
        var enabled = remaining > 0 && !IsSubmitting;
        if (IsInteractionEnabled != enabled)
        {
            IsInteractionEnabled = enabled;
            RefreshCommands();
        }
    }
}
