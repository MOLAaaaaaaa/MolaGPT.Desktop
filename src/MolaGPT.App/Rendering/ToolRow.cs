using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using MolaGPT.ViewModels;
using MolaGPT.Presentation;

namespace MolaGPT.App.Rendering;

public sealed class ToolRow : TranscriptRow, INotifyPropertyChanged, IDisposable
{
    /// <summary>How long a call is shown under way at the least. Codex reports a command only
    /// after it has run for a moment, which leaves a short one a few frames before it is done.</summary>
    private static readonly TimeSpan MinimumRun = TimeSpan.FromMilliseconds(600);

    private IReadOnlyList<ToolCallViewModel> _tools = [];
    private bool _isExpanded;
    private bool _bodyLoaded;
    private bool _isArchived;
    private HeaderState? _header;
    private IDisposable? _hold;
    private MarkupUnitBlock? _markup;
    private IReadOnlyDictionary<string, MarkupUnitBlock> _markups = new Dictionary<string, MarkupUnitBlock>();

    private sealed record HeaderState(string Label, string Preview, string Count, string Status,
        bool Successful, bool Error, bool Background, bool Stop, string Glyph, bool Group, string ErrorDetail,
        bool Shimmer, bool Spinner);

    public ToolRow(MessageViewModel message, ToolCallViewModel tool, int segment)
        : base(message, $"{message.RowKey()}:tool:{tool.Id}")
    {
        message.PropertyChanged += OnMessageChanged;
        SyncTools([tool]);
    }

    public ToolCallViewModel Tool => _tools[0];
    public MarkupUnitBlock? Markup => _markup;
    public bool HasMarkup => _markup is not null;
    public bool ShowStandardBody => !Tool.HasQuestionReview && (!HasMarkup || Tool.HasArguments || Tool.HasResultPreview || Tool.HasDetail);
    public void SetMarkups(IReadOnlyDictionary<string, MarkupUnitBlock> markups)
    {
        _markups = markups;
        SetMarkup(markups.GetValueOrDefault(Tool.Id));
        foreach (var item in GroupItems) item.SetMarkup(markups.GetValueOrDefault(item.Tool.Id));
    }
    public void SetMarkup(MarkupUnitBlock? markup)
    {
        if (Equals(_markup, markup)) return;
        _markup = markup;
        Notify(nameof(Markup));
        Notify(nameof(HasMarkup));
        Notify(nameof(ShowStandardBody));
        Refresh();
    }
    public void UpdateMarkupResult(MolaGptMarkupSplitter.MarkupUnit unit)
    {
        if (_markup is null) return;
        Tool.Label = unit.StatusText ?? unit.Inner ?? Tool.Label;
        Tool.Detail = unit.ErrorText ?? unit.Metadata;
        Tool.Status = unit.ToolVariant switch
        {
            MolaGptMarkupSplitter.Variant.Completed or MolaGptMarkupSplitter.Variant.Success => "completed",
            MolaGptMarkupSplitter.Variant.Error => "error",
            MolaGptMarkupSplitter.Variant.Cancelled => "cancelled",
            _ => "running"
        };
        SetMarkup(_markup with { Unit = unit });
    }
    public int CallCount => _tools.Count;
    internal IEnumerable<string> ToolIds => _tools.Select(tool => tool.Id);
    public bool IsGroup => _tools.Count > 1;
    private bool IsComputerGroup => IsGroup && Tool.GroupKey == ToolCallViewModel.ComputerUseKey;
    public string DisplayLabel => IsComputerGroup
        ? ToolCallViewModel.LabelFor(ToolCallViewModel.ComputerUseKey)
        : Tool.HasQuestionReview ? "问答记录" : Tool.DisplayLabel;
    public string HeaderArgPreview => _markup?.Unit.Metadata
        ?? _markup?.Unit.SearchChips?.FirstOrDefault()?.Text ?? Tool.HeaderArgPreview;
    public bool HasHeaderArgPreview => !string.IsNullOrEmpty(HeaderArgPreview);
    public string CountText => IsGroup && !IsComputerGroup ? $"+{_tools.Count - 1}" : string.Empty;
    public string IconGlyph => _markup is { } markup
        ? MolaGptMarkupBlockView.ToolIcon(markup.Unit,
            Tool.Name == "generate_image" ? "\uEB9F" : Tool.DisplayIconGlyph) : Tool.DisplayIconGlyph;
    public bool IsSuccessful => _tools.All(IsToolSuccessful);
    public bool IsError => _tools.Any(IsToolError);
    public bool IsBackgroundRunning => _tools.Any(tool => tool.IsBackgroundRunning);
    public bool CanStop => !IsGroup && Tool.IsBackgroundRunning;

    /// <summary>When the work went from running to done in front of the user, on
    /// the <see cref="FrameLoop.Now"/> clock; NaN for anything that arrived done.</summary>
    public double CompletedAt { get; private set; } = double.NaN;

    // A call still executing in the live turn. Gated on the message so a call left
    // "running" by an interrupted turn does not animate in the history forever.
    private bool IsInFlight => (Message.IsStreaming || Message.IsPending) && _tools.Any(tool => tool.IsInFlight || IsHeld(tool));

    /// <summary>Done, but not shown under way for long enough yet.</summary>
    private bool IsHeld(ToolCallViewModel tool) => Message.IsStreaming && !tool.IsInFlight
        && tool.InFlightSince is { } since && Stopwatch.GetElapsedTime(since) < MinimumRun;

    /// <summary>The ring means the work went to the background and the reply is
    /// not waiting on it; whatever the reply is waiting on sweeps its row instead.
    /// Never both on one header.</summary>
    public bool ShowsSpinner => IsBackgroundRunning;
    public bool IsShimmering => IsInFlight && !ShowsSpinner;
    public string ErrorDetail
    {
        get
        {
            if (IsGroup || !IsToolError(Tool)) return string.Empty;
            var detail = Tool.TaskCardOutput ?? Tool.Detail;
            if (string.IsNullOrWhiteSpace(detail)) return string.Empty;
            return detail[..Math.Min(detail.Length, 200)].Replace('\r', ' ').Replace('\n', ' ').Trim();
        }
    }
    public bool HasErrorDetail => IsError && ErrorDetail.Length > 0;
    public ObservableCollection<ToolRow> GroupItems { get; } = new();
    public Action? OnUserExpanded { get; set; }
    public bool AnimateEntrance { get; set; }

    public string StatusText
    {
        get
        {
            if (!IsGroup && IsHeld(Tool)) return "运行中";
            if (IsComputerGroup && !_tools.Any(t => t.IsInFlight))
                return ToolGroupViewModel.ComputerGroupStatus(_tools);
            if (IsError) return IsGroup ? $"{_tools.Count(IsToolError)} 失败" : "失败";
            if (IsBackgroundRunning) return "后台运行";
            if (IsSuccessful) return IsGroup ? $"{CallCount} 步完成" : Tool.StatusText;
            if (_tools.FirstOrDefault(tool => tool.IsReviewing) is { } reviewing) return reviewing.StatusText;
            if (IsComputerGroup && _tools.Any(t => t.ComputerStatus is not null))
            {
                var finished = _tools.Count(t => t.IsCompleted || t.ComputerStatus is not null);
                return $"{finished}/{CallCount}";
            }
            if (IsGroup) return $"{_tools.Count(IsToolSuccessful)}/{CallCount}";
            if (Tool.BackgroundTaskId is not null) return Tool.TaskState switch
            {
                "cancelled" => "已停止",
                "interrupted" => "已中断",
                "stop_requested" => "停止中",
                _ => "状态未知"
            };
            return Tool.StatusText;
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            Notify(nameof(IsExpanded));
            if (!value) return;
            OnUserExpanded?.Invoke();
            if (_bodyLoaded) return;
            _bodyLoaded = true;
            SyncGroupItems();
            Notify(nameof(BodyContent));
        }
    }

    public bool IsArchived
    {
        get => _isArchived;
        set
        {
            if (_isArchived == value) return;
            _isArchived = value;
            Notify(nameof(IsArchived));
        }
    }

    // Payload controls are created on first expansion, never on each streamed delta.
    public ToolRow? BodyContent => _bodyLoaded ? this : null;
    public bool IsArgumentsExpanded { get; set; }
    public bool IsResultExpanded { get; set; }

    public void SyncTools(IReadOnlyList<ToolCallViewModel> tools)
    {
        if (_tools.Count == tools.Count && _tools.SequenceEqual(tools)) return;
        var firstChanged = _tools.Count == 0 || !ReferenceEquals(_tools[0], tools[0]);
        var wasSingleExpanded = !IsGroup && _isExpanded && _bodyLoaded;
        foreach (var tool in _tools) tool.PropertyChanged -= OnToolChanged;
        _tools = tools.ToArray();
        foreach (var tool in _tools) tool.PropertyChanged += OnToolChanged;
        if (firstChanged)
        {
            Notify(nameof(Tool));
            UpdateQuestionBody();
        }
        if (_bodyLoaded)
        {
            SyncGroupItems();
            if (wasSingleExpanded && IsGroup)
            {
                GroupItems[0].IsArgumentsExpanded = IsArgumentsExpanded;
                GroupItems[0].IsResultExpanded = IsResultExpanded;
                GroupItems[0].IsExpanded = true;
            }
        }
        Refresh();
        ToolActivity?.Invoke(this, EventArgs.Empty);
    }

    private void SyncGroupItems()
    {
        if (!IsGroup)
        {
            foreach (var child in GroupItems) child.Dispose();
            GroupItems.Clear();
            return;
        }
        for (var i = 0; i < _tools.Count; i++)
        {
            if (i < GroupItems.Count && ReferenceEquals(GroupItems[i].Tool, _tools[i])) continue;
            var child = new ToolRow(Message, _tools[i], i) { OnUserExpanded = () => OnUserExpanded?.Invoke() };
            child.SetMarkup(_markups.GetValueOrDefault(_tools[i].Id));
            if (i < GroupItems.Count)
            {
                GroupItems[i].Dispose();
                GroupItems[i] = child;
            }
            else GroupItems.Add(child);
        }
        while (GroupItems.Count > _tools.Count)
        {
            GroupItems[^1].Dispose();
            GroupItems.RemoveAt(GroupItems.Count - 1);
        }
    }

    private bool IsToolSuccessful(ToolCallViewModel tool) => tool.IsCompleted && !IsHeld(tool)
        && (tool.BackgroundTaskId is null || tool.TaskState == "completed");
    private bool IsToolError(ToolCallViewModel tool) => !IsHeld(tool)
        && (tool.IsError || tool.TaskState is "failed" or "interrupted");

    private bool _reviewShown;
    private void UpdateQuestionBody()
    {
        Notify(nameof(ShowStandardBody));
        // Open on first resolution or history load, not on later deltas after a manual collapse.
        if (_reviewShown || !Tool.HasQuestionReview) return;
        _reviewShown = true;
        IsExpanded = true;
    }

    private void OnToolChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ToolCallViewModel.HasQuestionReview)) UpdateQuestionBody();
        if (e.PropertyName is nameof(ToolCallViewModel.ArgumentsJson) or nameof(ToolCallViewModel.ResultPreviewJson))
            Notify(nameof(ShowStandardBody));
        if (e.PropertyName is nameof(ToolCallViewModel.Status) or nameof(ToolCallViewModel.ArgumentsJson)
            or nameof(ToolCallViewModel.ResultPreviewJson) or nameof(ToolCallViewModel.TaskState)
            or nameof(ToolCallViewModel.Name) or nameof(ToolCallViewModel.Detail))
            ToolActivity?.Invoke(this, EventArgs.Empty);
        Refresh();
    }

    private void OnMessageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MessageViewModel.IsStreaming) or nameof(MessageViewModel.IsPending))
            Refresh();
    }

    private void Refresh()
    {
        if (_hold is null && _tools.FirstOrDefault(IsHeld) is { InFlightSince: { } since })
            _hold = DispatcherTimer.RunOnce(() => { _hold = null; Refresh(); }, MinimumRun - Stopwatch.GetElapsedTime(since));
        var next = new HeaderState(DisplayLabel, HeaderArgPreview, CountText, StatusText,
            IsSuccessful, IsError, IsBackgroundRunning, CanStop, IconGlyph, IsGroup, ErrorDetail,
            IsShimmering, ShowsSpinner);
        if (next == _header) return;
        if (_header is { } previous && (previous.Shimmer || previous.Spinner) && next.Successful)
        {
            CompletedAt = FrameLoop.Now;
            Notify(nameof(CompletedAt));
        }
        _header = next;
        foreach (var name in new[] { nameof(DisplayLabel), nameof(HeaderArgPreview), nameof(HasHeaderArgPreview),
                     nameof(CountText), nameof(StatusText), nameof(IsSuccessful), nameof(IsError),
                     nameof(IsBackgroundRunning), nameof(CanStop), nameof(IconGlyph),
                     nameof(IsGroup), nameof(CallCount), nameof(ErrorDetail), nameof(HasErrorDetail),
                     nameof(IsShimmering), nameof(ShowsSpinner) })
            Notify(name);
    }

    private void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    public event PropertyChangedEventHandler? PropertyChanged;
    public event EventHandler? ToolActivity;

    public void Dispose()
    {
        _hold?.Dispose();
        Message.PropertyChanged -= OnMessageChanged;
        foreach (var tool in _tools) tool.PropertyChanged -= OnToolChanged;
        foreach (var child in GroupItems) child.Dispose();
    }
}
