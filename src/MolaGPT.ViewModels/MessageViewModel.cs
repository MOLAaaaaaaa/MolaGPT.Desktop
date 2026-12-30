using System.Collections.ObjectModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Chat.Tools.ComputerUse;
using MolaGPT.Core.Chat.Tasks;
using MolaGPT.Core.Memory;
using MolaGPT.Core.Models;
using MolaGPT.Presentation;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.ViewModels;

/// <summary>A one-tap recovery offered on a failed turn's error banner.</summary>
public enum MessageErrorAction
{
    None = 0,
    /// <summary>Balance/model failure (e.g. HTTP 402) — open the model selector.</summary>
    SwitchModel,
    Retry,
    SignIn,
    AccountSecurity,
    ViewUsage
}

/// <summary>
/// One row in the chat scroll viewer. Content is the raw markdown source;
/// MarkdownPresenter re-renders it on every chunk (throttled).
///
/// Thinking lifecycle (drives the ThinkBlock UI):
/// <list type="number">
///   <item><see cref="AppendThinking"/> first call → record
///         <see cref="_thinkingStartedAt"/>, mark <see cref="IsThinkingActive"/>=true,
///         start a 100ms timer so <see cref="ThinkingElapsedSeconds"/> ticks live.</item>
///   <item>The first visible answer/tool delta after thinking freezes the
///         elapsed counter and closes the current thinking segment.</item>
///   <item><see cref="StopThinking"/> is also called by FinalizeAssistantMessage
///         to handle the edge case where reasoning fired but no normal
///         content arrived (e.g. cancelled mid-thought).</item>
/// </list>
///
/// We use <see cref="System.Threading.Timer"/> + a captured
/// <see cref="SynchronizationContext"/> to keep this VM platform-agnostic
/// (the ViewModels project deliberately carries no UI framework reference, so
/// it cannot reach for a dispatcher timer).
/// </summary>
public sealed partial class MessageViewModel : ObservableObject, IDisposable
{

    [GeneratedRegex("<DSanalysis\\b(?=[^>]*\\bdata-tool-type\\s*=\\s*['\"]image-gen['\"])[^>]*>[\\s\\S]*?</DSanalysis>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImageGenDsAnalysisRegex();

    [GeneratedRegex("<DSanalysis\\b(?=[^>]*\\bdata-tool-type\\s*=\\s*['\"](?!(?:python|mcp|image-action|code-search)['\"])[^'\"]+['\"])[^>]*>[\\s\\S]*?</DSanalysis>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HiddenDsAnalysisRegex();

    [GeneratedRegex("<DSanalysis\\b[^>]*>\\s*</DSanalysis>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyDsAnalysisRegex();

    [GeneratedRegex("<!--[\\s\\S]*?-->", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex("<ref\\b(?<attrs>[^>]*)>(?<inner>[\\s\\S]*?)</ref>|<ref\\b(?<attrs2>[^>]*)/?>", RegexOptions.IgnoreCase)]
    private static partial Regex RefTagRegex();

    // Everything after "source=" to the end of the attribute list, quotes and all;
    // ParseSourceIds treats quotes as separators. Matching a quoted value properly
    // meant a mismatched quote fell through to a bare-word alternative that stopped
    // at the first space — "20,21,24<curly quote>" then parsed as the single id 21,
    // dropping two citations with no sign anything was wrong. Models writing Chinese
    // produce curly and fullwidth quotes often enough that this has to be tolerated
    // rather than trusted. Safe because "source" is the only attribute a ref tag
    // carries; a second attribute here would have its digits read as ids.
    [GeneratedRegex("\\bsource\\s*=\\s*(?<value>[^>]*)", RegexOptions.IgnoreCase)]
    private static partial Regex RefSourceRegex();

    [GeneratedRegex("""<blockquote\b[^>]*\bclass\s*=\s*(?:"[^"]*\btool-status\b[^"]*"|'[^']*\btool-status\b[^']*')[^>]*>|<DSanalysis\b[^>]*>|<steel-step\b[^>]*>""", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StreamedMarkupOpenRegex();

    [GeneratedRegex("""<div\b[^>]*\bclass\s*=\s*(?:"[^"]*\bai-image-(?:pending-skeleton|error-card)\b[^"]*"|'[^']*\bai-image-(?:pending-skeleton|error-card)\b[^']*')[^>]*>""", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StreamedImageMarkupRegex();

    [ObservableProperty] private string _role;
    private string? _content;
    private StringBuilder? _streamContent;
    private int _tailStart;
    private bool _plainTail;
    /// <summary>Changes on structural updates or replacement, never on plain text appends.</summary>
    public int DisplayRevision { get; private set; }

    public string Content
    {
        get => _content ??= _streamContent!.ToString();
        set
        {
            var old = Content;
            if (value == old) return;
            OnPropertyChanging();
            _streamContent = null;
            _content = value;
            OnContentChanged(old, value);
            OnPropertyChanged();
        }
    }
    [ObservableProperty] private string? _messageId;
    internal string? AgentMessageId { get; set; }
    [ObservableProperty] private string? _parentMessageId;
    [ObservableProperty] private string? _thinking;
    [ObservableProperty] private DateTimeOffset _timestamp;
    [ObservableProperty] private bool _isStreaming;
    [ObservableProperty] private string? _modelLabel;
    [ObservableProperty] private string? _providerLabel;
    internal string? RoutesModelKey { get; set; }
    internal string? RoutesModelName { get; set; }
    [ObservableProperty] private Usage? _usage;
    [ObservableProperty] private IReadOnlyList<SourceReference>? _sources;
    [ObservableProperty] private JsonObject? _serverSubagents;
    [ObservableProperty] private IReadOnlyList<(string? ToolId, SubagentViewModel Agent)> _inlineAgents = [];
    [ObservableProperty] private IReadOnlyList<AttachmentChip>? _attachments;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArtifactRefs))]
    private IReadOnlyList<ArtifactRefChip>? _artifactRefs;
    [ObservableProperty] private string? _contentPartsJson;
    [ObservableProperty] private IReadOnlyList<MessageAttempt>? _retryAttempts;
    [ObservableProperty] private int _retryCurrentIndex;
    [ObservableProperty] private bool _historyLocked;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPersona))]
    private string? _personaId;
    [ObservableProperty] private string? _personaName;
    [ObservableProperty] private string? _personaAvatar;
    public event EventHandler<int>? VersionSelected;
    public bool HasPersona => !string.IsNullOrEmpty(PersonaId);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegenerate))]
    private bool _isLatestAssistant;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegenerate))]
    private bool _hasPreviousUser;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegenerate))]
    private bool _retryAvailable = true;
    public bool CanRegenerate => IsLatestAssistant && HasPreviousUser && RetryAvailable;
    [ObservableProperty] private bool _isPending;
    [ObservableProperty] private bool _isRoutesPending;
    [ObservableProperty] private bool _autoCollapseThinkingOnComplete = true;

    /// <summary>
    /// The user stopped this turn. Persisted so the bubble still explains itself
    /// after a reload, and so a turn that was stopped before producing anything
    /// keeps its action bar instead of collapsing to a blank gap.
    /// </summary>
    [ObservableProperty] private bool _wasStopped;

    [ObservableProperty] private string? _streamRunId;
    [ObservableProperty] private string? _streamRunStatus;
    [ObservableProperty] private long _streamRunStartedAt;
    [ObservableProperty] private bool _streamRunIsRegen;
    [ObservableProperty] private bool _streamRunIsContinue;
    [ObservableProperty] private string? _streamRunModelId;
    [ObservableProperty] private string? _streamRunModelLabel;
    [ObservableProperty] private bool _isStopPending;

    partial void OnIsStopPendingChanged(bool value)
    {
        if (_disposed) return;
        if (value)
        {
            // Only a turn run on the server can lose touch with whoever has to confirm.
            PendingLabel = StreamRunId is null ? "正在停止" : "停止待确认";
            PendingDetail = StreamRunId is null ? string.Empty : "等待网络恢复";
            IsPending = true;
            _explicitStatusUntil = DateTimeOffset.MaxValue;
            _pendingTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
        else if (PendingLabel is "停止待确认" or "正在停止")
        {
            _explicitStatusUntil = null;
            if (HasVisibleOutput || !IsStreaming)
                StopPending();
            else
            {
                _pendingStartedAt ??= DateTimeOffset.UtcNow;
                UpdatePendingCopy();
            }
        }
    }

    /// <summary>
    /// How the provider said the turn ended. Only a non-"stop" value is worth
    /// persisting; today the one the transcript reacts to is "length".
    /// </summary>
    [ObservableProperty] private string? _finishReason;
    [ObservableProperty] private string _pendingLabel = "回复处理中";
    [ObservableProperty] private string? _pendingDetail;
    public ObservableCollection<ToolCallViewModel> ToolCalls { get; } = new();
    public ObservableCollection<ThinkingSegmentViewModel> ThinkingSegments { get; } = new();
    public Dictionary<string, MolaGptMarkupSplitter.MarkupUnit> ServerToolResults { get; } = new();
    public ObservableCollection<MessageDisplayBlockViewModel> DisplayBlocks { get; } = new();

    /// <summary>True while the model is still emitting reasoning chunks.
    /// Drives the pulsing dot + "思考中…" header in ThinkBlock.</summary>
    [ObservableProperty] private bool _isThinkingActive;

    /// <summary>Wall-clock seconds since reasoning started.</summary>
    [ObservableProperty] private double _thinkingElapsedSeconds;

    /// <summary>When a turn fails with a recoverable cause, the view shows a small
    /// banner with a one-tap fix (e.g. switch model) instead of leaving the user
    /// to hunt for the control. <see cref="MessageErrorAction.None"/> hides it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionError))]
    [NotifyPropertyChangedFor(nameof(ActionErrorButtonLabel))]
    [NotifyPropertyChangedFor(nameof(HasErrorAction))]
    private MessageErrorAction _errorAction = MessageErrorAction.None;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionError))]
    private string? _actionErrorText;

    public bool HasActionError => !string.IsNullOrWhiteSpace(ActionErrorText);
    public bool HasErrorAction => ErrorAction != MessageErrorAction.None
        && (ErrorAction != MessageErrorAction.Retry || IsLatestAssistant);
    public bool IsAccountRestriction => RequestError?.Type is "account_restricted" or "work_account_paused";
    public bool ActionErrorButtonEnabled => ErrorAction != MessageErrorAction.Retry || CanRetryReply;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionErrorButtonEnabled))]
    private bool _canRetryReply = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionErrorButtonLabel))]
    [NotifyPropertyChangedFor(nameof(ActionErrorButtonEnabled))]
    private long _errorRetrySeconds;
    [ObservableProperty] private bool _isWorkContinuationAvailable;
    public ChatRequestError? RequestError { get; private set; }
    public bool HasRawErrorDetails => !string.IsNullOrWhiteSpace(RequestError?.RawDetails);

    public void RefreshErrorAction(bool canContinueWork = false, bool canRetry = true)
    {
        ErrorRetrySeconds = ErrorAction == MessageErrorAction.Retry && RequestError?.RetryAt is { } at
            ? Math.Max(0, (at - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 999) / 1000)
            : 0;
        CanRetryReply = canRetry && ErrorRetrySeconds == 0;
        IsWorkContinuationAvailable = RequestError?.IsPausedWork == true && canContinueWork;
    }

    public void SetRequestError(ChatRequestError? error)
    {
        RequestError = error;
        OnPropertyChanged(nameof(HasRawErrorDetails));
        SetActionableError(error switch
        {
            { NeedsSignIn: true } => MessageErrorAction.SignIn,
            { NextAction: "account_security" } => MessageErrorAction.AccountSecurity,
            { NextAction: "switch_model" } => MessageErrorAction.SwitchModel,
            { NextAction: "view_usage" } or { Type: "quota_exhausted" } => MessageErrorAction.ViewUsage,
            { Retryable: true, IsPausedWork: false } => MessageErrorAction.Retry,
            _ => MessageErrorAction.None
        }, error?.Message ?? string.Empty);
        RefreshErrorAction();
        OnPropertyChanged(nameof(RequestError));
        OnPropertyChanged(nameof(IsAccountRestriction));
        OnPropertyChanged(nameof(ActionErrorButtonEnabled));
    }

    public string ActionErrorButtonLabel => ErrorAction switch
    {
        MessageErrorAction.SwitchModel => "切换模型",
        MessageErrorAction.Retry => ErrorRetrySeconds > 0 ? $"{ErrorRetrySeconds} 秒后重试" : "重新回答",
        MessageErrorAction.SignIn => "重新登录",
        MessageErrorAction.AccountSecurity => "查看详情",
        MessageErrorAction.ViewUsage => "查看用量",
        _ => string.Empty
    };

    /// <summary>Attach a recoverable-error banner to this (assistant) message.</summary>
    public void SetActionableError(MessageErrorAction action, string text)
    {
        ActionErrorText = text;
        ErrorAction = action;
    }

    /// <summary>Context size when the agent summarized its own history during this
    /// turn; 0 when it did not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompaction))]
    [NotifyPropertyChangedFor(nameof(CompactionText))]
    private int _compactionTokensBefore;

    /// <summary>
    /// Why the cut happened — <c>manual</c> when the user pressed the button in the
    /// gauge, otherwise whatever the agent called its own trigger.
    ///
    /// Persisted beside the size because it cannot be re-derived afterwards, and
    /// "did I do this or did it happen to me" is the first question the marker has
    /// to answer. Null on rows written before this was recorded, which is why the
    /// text below still has an unqualified form.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompactionText))]
    private string? _compactionReason;

    /// <summary>
    /// What the history weighs now that it is a summary — the agent's own estimate,
    /// from counting characters rather than asking the model. 0 when unreported.
    ///
    /// Rendered with a 约 for exactly that reason: the next turn's real reading will
    /// not match it, and a number presented as measured would make that difference
    /// look like something going wrong.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CompactionText))]
    private int _compactionTokensAfter;

    /// <summary>
    /// How full the context was when this turn ended, and against which window.
    ///
    /// Stored per message rather than only on the gauge because the gauge is
    /// rebuilt from scratch on every conversation load — without this, reopening a
    /// conversation showed no reading at all until the user sent another turn.
    /// Deliberately not derived from <see cref="Usage"/>: that is the turn's total
    /// across every model call in the agent loop, which for a multi-call turn is
    /// several times the context size.
    /// </summary>
    [ObservableProperty] private int _contextTokens;

    [ObservableProperty] private int _contextWindow;

    public bool HasCompaction => CompactionTokensBefore > 0;

    /// <summary>The agent's own word for a user-requested compaction.</summary>
    public const string ManualCompactionReason = "manual";

    public string CompactionText => HasCompaction
        ? $"{CompactionKindText} · {CompactionSizeText}"
        : string.Empty;

    private string CompactionKindText => CompactionReason switch
    {
        null or "" => "上下文已压缩",
        ManualCompactionReason => "上下文已手动压缩",
        _ => "上下文已自动压缩"
    };

    /// <summary>
    /// The before, the after and the difference — "how much did that actually buy
    /// me" is the only question this marker gets asked twice.
    ///
    /// Falls back to the before-size alone when the agent reported no estimate,
    /// rather than filling the gap with a computed one. A savings figure derived
    /// from a number nobody gave us would be the least trustworthy thing on screen.
    /// </summary>
    private string CompactionSizeText
    {
        get
        {
            if (CompactionTokensAfter <= 0 || CompactionTokensAfter >= CompactionTokensBefore)
                return $"压缩前 {FormatTokens(CompactionTokensBefore)}";

            var saved = CompactionTokensBefore - CompactionTokensAfter;
            return $"{FormatTokens(CompactionTokensBefore)} → 约 {FormatTokens(CompactionTokensAfter)}"
                   + $"，省下 {FormatTokens(saved)}";
        }
    }

    /// <summary>
    /// Record that history was summarized away at this point in the conversation.
    ///
    /// Kept on the message on purpose: the fact is <em>positional</em> — it marks
    /// which point in the conversation the model can no longer see past — and a
    /// banner, which is by definition transient and placeless, cannot carry that.
    /// </summary>
    public void NoteCompaction(int tokensBefore, int tokensAfter = 0, string? reason = null)
    {
        if (tokensBefore <= 0) return;
        CompactionTokensBefore = tokensBefore;
        if (tokensAfter > 0) CompactionTokensAfter = tokensAfter;
        if (!string.IsNullOrWhiteSpace(reason)) CompactionReason = reason;
    }

    private static string FormatTokens(int tokens) => tokens switch
    {
        >= 1_000_000 => $"{tokens / 1_000_000d:0.#}M",
        >= 1_000 => $"{tokens / 1_000d:0}K",
        _ => tokens.ToString()
    };

    public bool HasThinking => !string.IsNullOrEmpty(Thinking);

    /// <summary>
    /// Whether the action bar (version switcher / retry / copy / stats) shows.
    /// Deliberately independent of whether the turn produced any text: an empty
    /// finished turn is exactly the one that needs a retry button, and because the
    /// version switcher lives inside this bar, hiding it on an empty attempt also
    /// strands the user with no way back to a non-empty one.
    /// </summary>
    public bool HasActions => Role == "assistant" && !IsStreaming && !IsPending;
    /// <summary>Shows the "已停止" marker. Only when the turn produced nothing —
    /// with partial content the text itself already shows where it stopped, and a
    /// banner would just be noise.</summary>
    public bool ShowStoppedNotice =>
        WasStopped && !IsStreaming && string.IsNullOrWhiteSpace(Content) && !HasToolCalls;

    /// <summary>Shows the "已达输出上限" marker. Unlike the stopped marker this one
    /// shows with partial content too: a cut-off answer reads like a finished one,
    /// and nothing in the text says the model had more to write.</summary>
    public bool ShowOutputLimitNotice => FinishReason == "length" && !IsStreaming && !IsPending;

    public bool HasResponseStats => Usage is not null || !string.IsNullOrWhiteSpace(ModelLabel)
        || RoutesModelName is not null || RoutesModelKey is not null;
    public bool HasAttachments => Attachments is { Count: > 0 };
    public bool HasArtifactRefs => ArtifactRefs is { Count: > 0 };
    public bool HasSources => Sources is { Count: > 0 };
    /// <summary>The chip that stands in for the whole source list. The list is
    /// "everything this turn searched", not "what the answer cited" — the inline
    /// pills carry that — so it is worth one line, not twenty numbered chips.</summary>
    public string SourcesLabel => $"{Sources?.Count ?? 0} 个来源";

    /// <summary>The files an external agent changed in this reply, each with its totals.</summary>
    public IReadOnlyList<AgentFileTotalsViewModel> FileChanges { get; private set; } = [];
    [ObservableProperty] private bool _isFileChangesExpanded;
    public bool HasFileChanges => FileChanges.Count > 0;
    public string FileChangesLabel => $"改动 {FileChanges.Count} 个文件";
    public string FileChangesAdded => $"+{FileChanges.Sum(f => f.Added)}";
    public string FileChangesRemoved => $"−{FileChanges.Sum(f => f.Removed)}";

    private void RefreshFileChanges()
    {
        FileChanges = ToolCalls
            .Where(tool => tool.Name == AgentTools.Edit && tool.IsCompleted)
            .SelectMany(tool => AgentFileChange.FromArguments(tool.ArgumentsJson))
            .GroupBy(change => change.Path, StringComparer.OrdinalIgnoreCase)
            .Select(file => new AgentFileTotalsViewModel(file.Key, file.Sum(c => c.Added), file.Sum(c => c.Removed)))
            .ToArray();
        OnPropertyChanged(nameof(FileChanges));
        OnPropertyChanged(nameof(HasFileChanges));
        OnPropertyChanged(nameof(FileChangesLabel));
        OnPropertyChanged(nameof(FileChangesAdded));
        OnPropertyChanged(nameof(FileChangesRemoved));
    }
    public bool HasToolCalls => ToolCalls.Count > 0;

    /// <summary>
    /// Set when this user-role message is a background task's notification rather
    /// than something the user typed. It stays a real user message — the agent's
    /// transcript has it as one, and retry, branching and history rebuilds all count
    /// on the two agreeing — and only the transcript draws it differently.
    /// </summary>
    public TaskNotice? TaskNotification => _taskNotice;
    public bool IsTaskNotification => _taskNotice is not null;
    private TaskNotice? _taskNotice;
    [ObservableProperty] private bool _assignmentCollapsed;

    public IReadOnlyList<RenderBlock>? AssignmentBlocks { get; private set; }

    internal void SetAssignmentStatus(string status)
    {
        if (_taskNotice is not { AgentMessage: not null } notice || notice.Status == status) return;
        if (!notice.IsAssignment)
        {
            // Format standalone section labels for display only. Copy retains the original prompt.
            var markdown = notice.AgentMessage;
            if (!markdown.Contains("```") && !markdown.Contains("~~~"))
                markdown = Regex.Replace(markdown, @"(?m)^【([^【】\r\n]+)】[ \t]*\r?$", "#### $1");
            AssignmentBlocks = MessageDocumentParser.Parse(markdown).Blocks;
            OnPropertyChanged(nameof(AssignmentBlocks));
        }
        _taskNotice = notice with { Status = status };
        OnPropertyChanged(nameof(TaskNotification));
    }

    /// <summary>The report sent to the model leaves out the delegated task's title; the notice line shows it.</summary>
    internal void NameTaskNotice(string title)
    {
        if (_taskNotice is not { } notice || notice.Label == title) return;
        _taskNotice = notice with { Label = title };
        OnPropertyChanged(nameof(TaskNotification));
    }

    public string VisibleContent => ProcessCitationRefs(ChatMessageText.StripSystemHints(Content));
    public IReadOnlyList<string> BranchSiblingIds { get; private set; } = [];
    public int BranchIndex { get; private set; }
    public bool HasBranches => BranchSiblingIds.Count > 1;
    public bool HasPreviousBranch => BranchIndex > 0;
    public bool HasNextBranch => BranchIndex + 1 < BranchSiblingIds.Count;
    public string BranchCounter => HasBranches ? $"{BranchIndex + 1}/{BranchSiblingIds.Count}" : string.Empty;
    public bool HasRetryBar => IsLatestAssistant && RetryAttempts is { Count: > 1 };
    public string RetryCounter => HasRetryBar ? $"{RetryCurrentIndex + 1}/{RetryAttempts!.Count}" : string.Empty;

    public void SetBranchSiblings(IReadOnlyList<string> siblingIds, int currentIndex)
    {
        BranchSiblingIds = siblingIds;
        BranchIndex = currentIndex;
        OnPropertyChanged(nameof(BranchSiblingIds));
        OnPropertyChanged(nameof(BranchIndex));
        OnPropertyChanged(nameof(HasBranches));
        OnPropertyChanged(nameof(HasPreviousBranch));
        OnPropertyChanged(nameof(HasNextBranch));
        OnPropertyChanged(nameof(BranchCounter));
    }

    /// <summary>请求发出到首个输出的秒数；未打点时为空。</summary>
    public double? FirstTokenSeconds =>
        _requestStartedAt is { } start && _firstOutputAt is { } first
            ? Math.Max(0, (first - start).TotalSeconds)
            : null;

    /// <summary>首个输出到上游结束的秒数，包含工具等待；未完成时为空。</summary>
    public double? GenerationSeconds =>
        _firstOutputAt is { } first && _streamCompletedAt is { } end
            ? Math.Max(0, (end - first).TotalSeconds)
            : null;

    /// <summary>
    /// 仅显示 Provider 按模型调用测得的速度。对话总耗时包含工具等待。
    /// </summary>
    public double? OutputTokensPerSecond => Usage?.TokensPerSecond;

    /// <summary>TTFT 数值文本，如 <c>1234ms</c>。</summary>
    public string? FirstTokenText =>
        FirstTokenSeconds is { } seconds ? $"{(long)Math.Round(seconds * 1000)}ms" : null;

    /// <summary>输入/输出 tokens 文本，如 <c>↑3710 ↓6322</c>；只有一侧时只显示那一侧。</summary>
    public string? TokensText =>
        (Usage?.PromptTokens, Usage?.CompletionTokens) switch
        {
            ({ } input, { } output) => $"↑{input} ↓{output}",
            ({ } input, null) => $"↑{input}",
            (null, { } output) => $"↓{output}",
            _ => null
        };

    /// <summary>平均速度的展示文本，如 <c>188.7 tok/s</c>。</summary>
    public string? SpeedText =>
        OutputTokensPerSecond is { } speed ? $"{speed:0.#} tok/s" : null;

    /// <summary>本轮花费，如 <c>$0.0123</c>；模型没有定价时为空。</summary>
    public string? CostText => Usage?.CostUsd is { } cost ? FormatCost(cost) : null;

    /// <summary>
    /// 便宜的回合常在 $0.01 以下，两位小数会把它们一律显示成 $0.00，看着像没花钱。
    /// 所以小额补到四位；上千美元的合计则收掉小数，那两位没有信息量。
    /// </summary>
    public static string FormatCost(double usd) => usd switch
    {
        >= 1000 => $"${usd:N0}",
        >= 0.01 or 0 => $"${usd:0.00}",
        _ => $"${usd:0.0000}"
    };

    public bool HasInlineStats => InlineStatsText.Length > 0;

    /// <summary>
    /// 动作条里跟在响应统计按钮后面的一行摘要，例如
    /// <c>TTFT: 1234ms · Tokens: ↑3710 ↓6322 · 188.7 tok/s</c>。
    /// 没有数据的段落自动省略；全都缺失时返回空串，由
    /// <see cref="HasInlineStats"/> 隐藏整段。
    /// </summary>
    public string InlineStatsText
    {
        get
        {
            var parts = new List<string>(4);
            if (FirstTokenText is { } ttft) parts.Add($"TTFT: {ttft}");
            if (TokensText is { } tokens) parts.Add($"Tokens: {tokens}");
            if (CostText is { } cost) parts.Add(cost);
            if (SpeedText is { } speed) parts.Add(speed);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// 从历史版本恢复时序。持久化的是秒数而不是时刻，这里以当前时刻为锚点反推，
    /// 使 <see cref="FirstTokenSeconds"/> / <see cref="GenerationSeconds"/> 精确复现。
    /// </summary>
    public void RestoreTurnTiming(double? firstTokenSeconds, double? generationSeconds)
    {
        if (firstTokenSeconds is not { } latency)
        {
            _requestStartedAt = null;
            _firstOutputAt = null;
            _streamCompletedAt = null;
        }
        else
        {
            var start = DateTimeOffset.UtcNow;
            _requestStartedAt = start;
            _firstOutputAt = start + TimeSpan.FromSeconds(latency);
            _streamCompletedAt = generationSeconds is { } generation
                ? _firstOutputAt.Value + TimeSpan.FromSeconds(generation)
                : null;
        }
        NotifyTurnStatsChanged();
    }

    /// <summary>
    /// 标记本轮请求已真正发出（在 <c>provider.StreamChatAsync</c> 之前）。
    /// 幂等：续流重连不覆盖最初起点；重试由 <see cref="BeginRetryAttempt"/> 先清零。
    /// </summary>
    public void MarkRequestStarted()
    {
        if (_disposed || _requestStartedAt is not null) return;
        _requestStartedAt = DateTimeOffset.UtcNow;
        NotifyTurnStatsChanged();
    }

    /// <summary>记录请求发出后的首个输出。正文、思考、工具卡任一先到都算。</summary>
    private void MarkFirstOutput()
    {
        if (_disposed || _requestStartedAt is null || _firstOutputAt is not null) return;
        _firstOutputAt = DateTimeOffset.UtcNow;
        NotifyTurnStatsChanged();
    }

    private void NotifyTurnStatsChanged()
    {
        OnPropertyChanged(nameof(FirstTokenSeconds));
        OnPropertyChanged(nameof(GenerationSeconds));
        OnPropertyChanged(nameof(OutputTokensPerSecond));
        OnPropertyChanged(nameof(FirstTokenText));
        OnPropertyChanged(nameof(TokensText));
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(CostText));
        OnPropertyChanged(nameof(InlineStatsText));
        OnPropertyChanged(nameof(HasInlineStats));
    }

    private DateTimeOffset? _thinkingStartedAt;
    private DateTimeOffset? _pendingStartedAt;

    /// <summary>
    /// 本轮的时序打点：请求真正发出、首个输出到达、上游结束。三者都是 UTC 时刻，
    /// 只在一次回答版本内有效——切换重试版本时随版本存取，重新生成时清零。
    /// </summary>
    private DateTimeOffset? _requestStartedAt;
    private DateTimeOffset? _firstOutputAt;
    private DateTimeOffset? _streamCompletedAt;

    private System.Threading.Timer? _elapsedTimer;
    private System.Threading.Timer? _pendingTimer;

    /// <summary>Holds streamed text back and releases it at a readable rate.
    /// Both the answer and the reasoning go through this one instance, so they
    /// share a single rate budget: two independent throttles would have let a
    /// turn that reasons and answers at once emit at twice the intended
    /// speed.</summary>
    private readonly StreamPacer _pacer = new();
    private System.Threading.Timer? _paceTimer;
    private readonly System.Threading.Lock _paceLock = new();
    private readonly System.Diagnostics.Stopwatch _paceClock = new();
    private bool _paceScheduled;
    private string? _streamedMarkupCloseTag;

    /// <summary>Whether the active segment currently shows anything. Tracked so a
    /// delta only rebuilds the display blocks when that answer changes.</summary>
    private bool _activeThinkingVisible;
    private bool _activeThinkingHasToolMarker;
    private readonly SynchronizationContext? _syncContext;
    private ThinkingSegmentViewModel? _activeThinkingSegment;
    private int _nextDisplaySequence;
    private bool _disposed;

    public MessageViewModel(string role, string content, DateTimeOffset timestamp)
    {
        _role = role;
        _content = content;
        _timestamp = timestamp;
        _taskNotice = role == ChatMessage.RoleUser ? TaskNotice.TryParse(content) : null;
        // Capture the UI sync context if we were constructed on the UI thread
        // (which is the normal case — ChatViewModel.AppendUserMessage and
        // BeginAssistantMessage both run on the dispatcher). Falls back to
        // null on background threads, in which case the timer ticks fire on
        // a thread pool thread and WPF's binding system marshals back.
        _syncContext = SynchronizationContext.Current;
        ToolCalls.CollectionChanged += (_, _) =>
        {
            _activeThinkingHasToolMarker = _activeThinkingSegment?.Source.Contains("data-tool-call", StringComparison.OrdinalIgnoreCase) == true;
            OnPropertyChanged(nameof(HasToolCalls));
            RebuildDisplayBlocks();
        };
        ThinkingSegments.CollectionChanged += (_, _) => RebuildDisplayBlocks();
        RebuildDisplayBlocks();
    }

    public void AppendDelta(string delta)
    {
        if (_disposed || string.IsNullOrEmpty(delta)) return;
        MarkFirstOutput();

        if (IsStreaming)
        {
            AppendStreamingDelta(delta);
        }
        else
        {
            Content += delta;
        }

        // First content delta after thinking → freeze the elapsed counter
        // and stop the pulsing UI. This is the "思考已完成" transition.
        if (IsThinkingActive && HasThinking)
        {
            StopThinking();
        }
    }

    private void AppendStreamingDelta(string delta)
    {
        if (_streamedMarkupCloseTag is null
            && !StreamedMarkupOpenRegex().IsMatch(delta)
            && !StreamedImageMarkupRegex().IsMatch(delta)
            && !delta.Contains("**问答记录", StringComparison.Ordinal))
        {
            _pacer.Enqueue(PacedStream.Answer, delta);
            SchedulePaceFrame();
            return;
        }

        // Tool markup is structural SSE content. Revealing it one character at
        // a time briefly turns incomplete tags into visible Markdown and makes
        // the text inside the card inherit the answer's tail effect.
        FlushPendingDelta();
        Content += delta;
        TrackStreamedMarkup(delta);
    }

    private void TrackStreamedMarkup(string text)
    {
        var cursor = 0;
        while (cursor < text.Length)
        {
            if (_streamedMarkupCloseTag is { } closeTag)
            {
                var close = text.IndexOf(closeTag, cursor, StringComparison.OrdinalIgnoreCase);
                if (close < 0) return;

                cursor = close + closeTag.Length;
                _streamedMarkupCloseTag = null;
            }

            var open = StreamedMarkupOpenRegex().Match(text, cursor);
            if (!open.Success) return;

            _streamedMarkupCloseTag = open.Value.StartsWith("<DSanalysis", StringComparison.OrdinalIgnoreCase)
                ? "</DSanalysis>"
                : open.Value.StartsWith("<steel-step", StringComparison.OrdinalIgnoreCase)
                    ? "</steel-step>"
                    : "</blockquote>";
            cursor = open.Index + open.Length;
        }
    }

    /// <summary>
    /// The whole answer, including any tail the pacer is still revealing.
    ///
    /// <see cref="Content"/> is what the transcript shows, and after the stream
    /// ends it deliberately lags for up to a couple of seconds while the last
    /// words play out. Everything that captures the finished text — persistence,
    /// the history sent with the next request, title generation — has to read
    /// this instead, or it saves a truncated answer that nothing would report.
    /// </summary>
    public string FullContent
    {
        get
        {
            var pending = _pacer.PendingAnswer;
            return pending.Length == 0 ? Content : Content + pending;
        }
    }

    internal string FullThinking => (Thinking ?? string.Empty) + _pacer.PendingThinking;

    /// <summary>Whether text is still being revealed. Stays true through the
    /// post-stream drain, after <see cref="IsStreaming"/> has gone false, and is
    /// what the trailing fade keys off.</summary>
    [ObservableProperty] private bool _isRevealing;

    /// <summary>
    /// Reveal every queued character immediately.
    ///
    /// This is the escape hatch for the places where the display has to be in
    /// step with the model right now rather than a fraction of a second behind:
    /// a tool card about to record its offset in the text, a cancelled turn, a
    /// wholesale content replacement. Ordinary completion does not go through
    /// here — see <see cref="CompleteStreaming"/>.
    /// </summary>
    public void FlushPendingDelta()
    {
        if (_disposed) return;
        _pacer.DumpAll(EmitPaced);
        StopPaceFrames();
    }

    /// <summary>
    /// Upstream has finished producing text.
    ///
    /// Reasoning is released whole, and the answer switches to a bounded drain
    /// so the last words are not slammed onto the screen in one frame — which is
    /// exactly what a dump-on-finish does, and what the tapering batch size
    /// during streaming exists to avoid in the first place.
    /// </summary>
    public void CompleteStreaming()
    {
        if (_disposed) return;
        _streamCompletedAt ??= DateTimeOffset.UtcNow;
        NotifyTurnStatsChanged();
        _pacer.Complete(EmitPaced);
        _streamedMarkupCloseTag = null;
        if (_pacer.HasPending) SchedulePaceFrame();
        else StopPaceFrames();
    }

    /// <summary>Swaps the whole answer for a new one. The queue is discarded
    /// rather than drained: the caller is supplying the complete text, so
    /// anything still in flight is already part of it.</summary>
    public void ReplaceContent(string text)
    {
        if (_disposed) return;
        _pacer.Reset();
        StopPaceFrames();
        _streamedMarkupCloseTag = null;
        Content = text;
    }

    /// <summary>追加服务端工具新卡片并同步更新当前重试版本；消息已释放时返回 false。</summary>
    public bool AppendToolResult(string html)
    {
        if (_disposed) return false;
        var next = FullContent + "\n\n" + html;
        if (RetryAttempts is { Count: > 0 } attempts
            && RetryCurrentIndex >= 0 && RetryCurrentIndex < attempts.Count)
        {
            var updated = attempts.ToArray();
            updated[RetryCurrentIndex] = updated[RetryCurrentIndex] with { Content = next };
            RetryAttempts = updated;
        }
        ReplaceContent(next);
        return true;
    }

    public void ApplyResponsePostProcessing(IReadOnlyList<ResponseRegexRule> rules, int startIndex = 0)
    {
        if (_disposed) return;
        var full = FullContent;
        var offsets = ToolCalls.Select(tool => tool.ContentOffset)
            .Concat(ThinkingSegments.Select(segment => segment.ContentOffset))
            .ToArray();
        var processed = ResponsePostProcessor.Apply(full, rules, startIndex, offsets);
        if (string.Equals(processed, full, StringComparison.Ordinal)) return;

        for (var i = 0; i < ToolCalls.Count; i++)
            ToolCalls[i].ContentOffset = offsets[i];
        for (var i = 0; i < ThinkingSegments.Count; i++)
            ThinkingSegments[i].ContentOffset = offsets[ToolCalls.Count + i];

        FlushPendingThinking();
        ReplaceContent(processed);
    }

    public void FinishStreaming()
    {
        if (_disposed) return;
        CompleteStreaming();
        IsStreaming = false;
    }

    // ---- pacing frame loop -------------------------------------------------

    private void SchedulePaceFrame()
    {
        lock (_paceLock)
        {
            if (_disposed || _paceScheduled) return;
            _paceScheduled = true;
            _paceTimer ??= new System.Threading.Timer(
                _ => PostPaceFrame(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _paceTimer.Change(StreamPacer.FrameInterval, Timeout.InfiniteTimeSpan);
        }

        if (!IsRevealing) IsRevealing = true;
    }

    private void StopPaceFrames()
    {
        lock (_paceLock)
        {
            _paceScheduled = false;
            _paceTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _paceClock.Reset();
        }

        if (!IsStreaming) FreezeStreamContent();
        if (IsRevealing) IsRevealing = false;
    }

    private void PostPaceFrame()
    {
        if (_disposed) return;
        if (_syncContext is not null) _syncContext.Post(_ => PaceFrame(), null);
        else PaceFrame();
    }

    /// <summary>
    /// One frame of playout.
    ///
    /// The elapsed time is measured rather than assumed to be the timer period.
    /// A <see cref="System.Threading.Timer"/> on Windows resolves to about
    /// 15.6ms and coalesces under load, so a fixed batch per tick makes output
    /// <em>slower</em> exactly when the UI thread is already struggling —
    /// punishing the user twice. Feeding the real delta to the pacer keeps the
    /// perceived rate flat across a stutter instead.
    /// </summary>
    private void PaceFrame()
    {
        if (_disposed) return;

        double elapsedMs;
        lock (_paceLock)
        {
            _paceScheduled = false;
            elapsedMs = _paceClock.IsRunning ? _paceClock.Elapsed.TotalMilliseconds : 0;
            _paceClock.Restart();
        }

        _pacer.Drain(elapsedMs, EmitPaced);

        if (_pacer.HasPending) SchedulePaceFrame();
        else StopPaceFrames();
    }

    private void EmitPaced(PacedStream kind, string text)
    {
        if (_disposed || text.Length == 0) return;
        if (kind == PacedStream.Thinking)
        {
            CommitThinking(text);
            return;
        }

        // Only a plain suffix is independent of earlier tool offsets and citation rewrites.
        if (!_plainTail || IsPending || Role != "assistant" || text.AsSpan().ContainsAny('<', '>', '`')
            || DisplayBlocks.Count == 0 || !DisplayBlocks[^1].IsText)
        {
            Content += text;
            return;
        }

        OnPropertyChanging(nameof(Content));
        _streamContent ??= new StringBuilder(Content);
        _streamContent.Append(text);
        _content = null;
        DisplayBlocks[^1].SetStreamText(_streamContent, _tailStart);
        OnPropertyChanged(nameof(VisibleContent));
        OnPropertyChanged(nameof(Content));
    }

    public void AppendThinking(string delta)
    {
        if (_disposed || string.IsNullOrEmpty(delta)) return;
        MarkFirstOutput();

        // Opening a segment is structural — the card has to appear on the first
        // delta — so it is never deferred. Only the text is.
        if (_thinkingStartedAt is null)
        {
            _thinkingStartedAt = DateTimeOffset.UtcNow;
            ThinkingElapsedSeconds = 0;
            IsThinkingActive = true;
            _activeThinkingSegment = CreateThinkingSegment();
            _activeThinkingVisible = false;
            EnsureElapsedTimer();
        }
        else if (_activeThinkingSegment is null)
        {
            _activeThinkingSegment = CreateThinkingSegment();
            _activeThinkingSegment.IsThinking = IsThinkingActive;
            _activeThinkingSegment.ElapsedSeconds = ThinkingElapsedSeconds;
            _activeThinkingVisible = false;
        }

        // Reasoning arrives token by token and is the longest text in the turn,
        // so it gets the same coalescing the answer has always had. Without it
        // every token re-rendered the whole segment: a minute of reasoning at a
        // few hundred characters a second means thousands of full re-renders of
        // a body that ends up tens of thousands of characters long.
        if (!IsStreaming)
        {
            CommitThinking(delta);
            return;
        }

        _pacer.Enqueue(PacedStream.Thinking, delta);
        SchedulePaceFrame();
    }

    /// <summary>
    /// Applies queued reasoning text to the aggregate and to the segment it
    /// belongs to.
    ///
    /// The display-block list is deliberately not rebuilt here. Growing a
    /// segment's text changes no block's identity, offset or count, so the list
    /// is already correct — and rebuilding it re-sorted every tool call and
    /// segment and re-scanned all of their text, which over a long reasoning
    /// turn cost more than the rendering did. The one thing a delta can change
    /// is whether a segment holding nothing but hidden markup has become
    /// visible, or a half-streamed marker has just closed and hidden it.
    /// </summary>
    private void CommitThinking(string text)
    {
        if (_disposed || text.Length == 0) return;

        Thinking = (Thinking ?? string.Empty) + text;
        OnPropertyChanged(nameof(HasThinking));

        if (_activeThinkingSegment is not { } segment) return;
        var checkToolEnd = ToolCalls.Count > 0 && text.Contains('>');
        var previousToolEnd = checkToolEnd
            ? segment.Source.LastIndexOf("</blockquote>", StringComparison.OrdinalIgnoreCase) : -1;
        segment.Append(text);
        if (!_activeThinkingHasToolMarker && text.Contains('>'))
            _activeThinkingHasToolMarker = segment.Source.Contains("data-tool-call", StringComparison.OrdinalIgnoreCase);
        if (checkToolEnd && _activeThinkingHasToolMarker
            && segment.Source.LastIndexOf("</blockquote>", StringComparison.OrdinalIgnoreCase) > previousToolEnd)
            ApplyServerToolMarkers(segment.Source);
        if (_activeThinkingHasToolMarker && (ToolCalls.Count > 0 || ThinkingSegments.Count > 1))
            OnPropertyChanged(nameof(ThinkingSegments));

        // Visibility can only move when a marker character is in play: a
        // construct that hides a segment has to open with '<' and close with
        // '>'. Ordinary reasoning arriving at a segment that is already showing
        // cannot change the answer, and skipping the check there keeps four
        // regex passes over the longest text in the turn off the streaming path
        // — reasoning that happens to discuss markup would otherwise land on
        // the slow path for every delta.
        if (_activeThinkingVisible && !text.AsSpan().ContainsAny('<', '>')) return;

        var visible = IsThinkingSegmentVisible(segment);
        if (visible == _activeThinkingVisible) return;

        _activeThinkingVisible = visible;
        RebuildDisplayBlocks();
    }

    /// <summary>Commit any queued reasoning immediately, so persistence and the
    /// finished card never miss the tail waiting for the next frame.</summary>
    public void FlushPendingThinking()
    {
        if (_disposed) return;
        _pacer.DumpThinking(EmitPaced);
    }

    /// <summary>Freeze the elapsed counter and clear active state. Called
    /// when normal content starts arriving or when streaming finalizes.
    ///
    /// Only the reasoning queue is drained here. Draining the answer too — as
    /// this used to — would dump the answer's backlog at the exact moment the
    /// first answer token arrives, which is the one transition the pacing is
    /// most visible on.</summary>
    public void StopThinking()
    {
        FlushPendingThinking();
        if (_thinkingStartedAt is { } start)
            ThinkingElapsedSeconds = (DateTimeOffset.UtcNow - start).TotalSeconds;
        if (_activeThinkingSegment is { } segment)
        {
            segment.ElapsedSeconds = ThinkingElapsedSeconds;
            segment.IsThinking = false;
            if (AutoCollapseThinkingOnComplete)
                segment.IsExpanded = false;
        }
        _activeThinkingSegment = null;
        _thinkingStartedAt = null;
        IsThinkingActive = false;
        _elapsedTimer?.Dispose();
        _elapsedTimer = null;
    }

    public void BeginRetryAttempt()
    {
        var attempts = RetryAttempts?.ToList() ?? new List<MessageAttempt>();
        if (attempts.Count == 0)
            attempts.Add(CaptureRetryAttempt());

        Content = string.Empty;
        Thinking = null;
        WasStopped = false;
        SetRequestError(null);
        FinishReason = null;
        ThinkingSegments.Clear();
        ToolCalls.Clear();
        DisplayBlocks.Clear();
        // The attempt above already captured everything the pacer was still
        // holding, so the queue is discarded rather than drained into the empty
        // content the retry starts from.
        _pacer.Reset();
        StopPaceFrames();
        _streamedMarkupCloseTag = null;
        _activeThinkingSegment = null;
        _activeThinkingVisible = false;
        _thinkingStartedAt = null;
        _requestStartedAt = null;
        _firstOutputAt = null;
        _streamCompletedAt = null;
        NotifyTurnStatsChanged();
        _nextDisplaySequence = 0;
        ThinkingElapsedSeconds = 0;
        Usage = null;
        Sources = null;
        ServerSubagents = null;
        RetryAttempts = attempts;
        RetryCurrentIndex = attempts.Count - 1;
    }

    public void CommitRetryAttempt()
    {
        var attempts = RetryAttempts?.ToList() ?? new List<MessageAttempt>();
        attempts.Add(CaptureRetryAttempt());
        RetryAttempts = attempts;
        RetryCurrentIndex = attempts.Count - 1;
    }

    public void BeginContinuationAttempt()
    {
        var previous = CaptureRetryAttempt();
        BeginRetryAttempt();
        Content = previous.Content;
        Thinking = previous.Thinking;
        ServerSubagents = (JsonObject?)previous.Subagents?.DeepClone();
        if (previous.ToolCalls is not null)
            foreach (var tool in previous.ToolCalls) ApplyToolDelta(tool);
        if (previous.ThinkingSegments is not null) RestoreThinkingSegments(previous.ThinkingSegments);
    }

    internal MessageAttempt CaptureRetryAttempt(bool includePendingThinking = false)
    {
        var pendingThinking = includePendingThinking ? _pacer.PendingThinking : string.Empty;
        var thinkingSegments = ThinkingSegments.Count == 0
            ? null
            : ThinkingSegments
                .Where(segment => !string.IsNullOrWhiteSpace(segment.Source)
                    || pendingThinking.Length > 0 && ReferenceEquals(segment, _activeThinkingSegment))
                .Select(segment => new ThinkingSegmentDelta(
                    ReferenceEquals(segment, _activeThinkingSegment) ? segment.Source + pendingThinking : segment.Source,
                    segment.ContentOffset,
                    segment.ElapsedSeconds,
                    segment.TimelineIndex))
                .ToArray();
        var toolCalls = ToolCalls.Count == 0
            ? null
            : ToolCalls
                .Select(tool => new ToolCallDelta(
                    tool.Id,
                    tool.Name,
                    tool.Status,
                    tool.Label,
                    tool.Summary,
                    tool.Detail,
                    tool.ArgumentsJson,
                    tool.ResultPreviewJson,
                    tool.Provider,
                    tool.ContentOffset,
                    tool.TimelineIndex,
                    tool.BackgroundTaskId,
                    tool.TaskState,
                    Origin: tool.Origin))
                .ToArray();

        return new MessageAttempt(
            FullContent,
            ModelLabel,
            Usage,
            Sources,
            WasStopped,
            pendingThinking.Length == 0 ? Thinking : Thinking + pendingThinking,
            thinkingSegments,
            toolCalls,
            FirstTokenSeconds,
            GenerationSeconds,
            PersonaId,
            PersonaName,
            FinishReason, (JsonObject?)ServerSubagents?.DeepClone(), RequestError, RoutesModelKey, RoutesModelName);
    }

    [RelayCommand(CanExecute = nameof(CanPreviousAttempt))]
    private void PreviousAttempt() => SelectAttempt(RetryCurrentIndex - 1);

    [RelayCommand(CanExecute = nameof(CanNextAttempt))]
    private void NextAttempt() => SelectAttempt(RetryCurrentIndex + 1);

    private bool CanPreviousAttempt() => !HistoryLocked && !IsStreaming && RetryAttempts is { Count: > 1 } && RetryCurrentIndex > 0;
    private bool CanNextAttempt() => !HistoryLocked && !IsStreaming && RetryAttempts is { Count: > 1 } && RetryCurrentIndex < RetryAttempts.Count - 1;

    public void ChooseAttempt(int index)
    {
        if (HistoryLocked || IsStreaming || RetryAttempts is null || index < 0 || index >= RetryAttempts.Count) return;
        SelectAttempt(index);
    }

    private void SelectAttempt(int index, bool notify = true)
    {
        if (RetryAttempts is not { Count: > 0 } attempts) return;
        var previousIndex = RetryCurrentIndex;
        index = Math.Max(0, Math.Min(index, attempts.Count - 1));
        var attempt = attempts[index];
        _pacer.Reset();
        StopPaceFrames();

        // Retry version switching should replace the whole rendered answer,
        // not keep tool/thinking UI fragments from another attempt.
        StopPending();
        IsStreaming = false;
        StopThinking();
        ToolCalls.Clear();
        ThinkingSegments.Clear();
        _nextDisplaySequence = 0;

        Content = attempt.Content;
        Thinking = attempt.Thinking;
        ModelLabel = attempt.ModelLabel;
        RoutesModelKey = attempt.RoutesModelKey;
        RoutesModelName = attempt.RoutesModelName;
        PersonaId = attempt.PersonaId;
        PersonaName = attempt.PersonaName;
        Usage = attempt.Usage;
        Sources = attempt.Sources;
        ServerSubagents = (JsonObject?)attempt.Subagents?.DeepClone();
        WasStopped = attempt.WasStopped;
        SetRequestError(attempt.Error);
        FinishReason = attempt.FinishReason;
        if (attempt.ToolCalls is { Count: > 0 })
        {
            foreach (var toolCall in attempt.ToolCalls)
                ApplyToolDelta(toolCall);
        }
        if (!string.IsNullOrWhiteSpace(attempt.Thinking))
        {
            RestoreThinkingSegments(attempt.ThinkingSegments is { Count: > 0 }
                ? attempt.ThinkingSegments
                : [new ThinkingSegmentDelta(attempt.Thinking, 0)]);
        }
        // 放在工具卡/思考段恢复之后：ApplyToolDelta 会记首个输出，这里必须覆盖它。
        RestoreTurnTiming(attempt.FirstTokenSeconds, attempt.GenerationSeconds);
        RetryCurrentIndex = index;
        if (notify) VersionSelected?.Invoke(this, previousIndex);
    }

    internal void RestoreAttempt(int index) => SelectAttempt(index, false);

    partial void OnHistoryLockedChanged(bool value)
    {
        PreviousAttemptCommand.NotifyCanExecuteChanged();
        NextAttemptCommand.NotifyCanExecuteChanged();
    }

    public void StartPending(bool routes)
    {
        if (_disposed) return;
        IsRoutesPending = routes;
        _pendingStartedAt = DateTimeOffset.UtcNow;
        _explicitStatusUntil = null;
        IsPending = true;
        UpdatePendingCopy();
    }

    /// <summary>
    /// Keep an explicit phase legible before returning to elapsed-time labels.
    /// </summary>
    private static readonly TimeSpan ExplicitStatusHold = TimeSpan.FromSeconds(4);
    private DateTimeOffset? _explicitStatusUntil;

    public void SetPendingStatus(string label, string? detail = null, bool? routes = null)
    {
        if (_disposed) return;
        if (routes is { } value) IsRoutesPending = value;
        PendingLabel = label;
        PendingDetail = detail;
        var now = DateTimeOffset.UtcNow;
        _explicitStatusUntil = now + ExplicitStatusHold;
        _pendingStartedAt ??= now;
        IsPending = true;
        SchedulePendingCopy(ExplicitStatusHold);
    }

    public void ApplyToolDelta(ToolCallDelta delta)
    {
        if (_disposed) return;
        MarkFirstOutput();
        StopPending();
        var existing = ToolCalls.FirstOrDefault(t => t.Id == delta.Id);
        if (existing is null)
        {
            StopThinking();
            FlushPendingDelta();
            existing = new ToolCallViewModel(delta.Id, delta.Name);
            existing.ContentOffset = delta.ContentOffset ?? Content.Length;
            existing.TimelineIndex = delta.TimelineIndex ?? _nextDisplaySequence++;
            AdvanceNextDisplaySequence(existing.TimelineIndex);
            ToolCalls.Add(existing);
        }

        existing.Apply(delta);
        if (existing.Name == AgentTools.Edit && existing.IsCompleted) RefreshFileChanges();
        if (existing.Origin == ToolCallOrigin.Arguments)
        {
            foreach (var segment in ThinkingSegments) ApplyServerToolMarkers(segment.Source);
            ApplyServerToolMarkers(Content);
        }
        RebuildDisplayBlocks();
    }

    public void StopPending()
    {
        if (!IsPending && _pendingTimer is null) return;
        IsPending = false;
        _pendingStartedAt = null;
        _explicitStatusUntil = null;
        _pendingTimer?.Dispose();
        _pendingTimer = null;
    }

    private void PostUpdatePendingCopy()
    {
        if (_disposed) return;
        if (_syncContext is not null) _syncContext.Post(_ => UpdatePendingCopy(), null);
        else UpdatePendingCopy();
    }

    private void SchedulePendingCopy(TimeSpan delay)
    {
        _pendingTimer ??= new System.Threading.Timer(_ => PostUpdatePendingCopy());
        _pendingTimer.Change(Math.Max(1, (long)Math.Ceiling(delay.TotalMilliseconds)), Timeout.Infinite);
    }

    private void UpdatePendingCopy()
    {
        if (_disposed || !IsPending || _pendingStartedAt is null || IsStopPending) return;
        var now = DateTimeOffset.UtcNow;
        if (_explicitStatusUntil is { } until && now < until)
        {
            SchedulePendingCopy(until - now);
            return;
        }
        _explicitStatusUntil = null;
        var elapsed = now - _pendingStartedAt.Value;

        // Nothing changes between these two thresholds, or after the last one.
        var next = elapsed < TimeSpan.FromMilliseconds(900) ? TimeSpan.FromMilliseconds(900) : TimeSpan.FromSeconds(10);
        if (elapsed < next) SchedulePendingCopy(next - elapsed);

        if (IsRoutesPending)
        {
            if (elapsed >= TimeSpan.FromSeconds(10))
            {
                PendingLabel = "MolaGPT Routes 工作中";
                PendingDetail = "正在选择模型";
            }
            else if (elapsed >= TimeSpan.FromMilliseconds(900))
            {
                PendingLabel = "初始化模型";
                PendingDetail = "分类用户问题";
            }
            else
            {
                PendingLabel = "MolaGPT Routes 工作中";
                PendingDetail = "分类用户问题";
            }
            return;
        }

        if (elapsed >= TimeSpan.FromSeconds(10))
        {
            PendingLabel = "继续等待回答";
            PendingDetail = null;
        }
        else if (elapsed >= TimeSpan.FromMilliseconds(900))
        {
            PendingLabel = "等待模型回答";
            PendingDetail = null;
        }
        else
        {
            PendingLabel = "回复处理中";
            PendingDetail = null;
        }
    }

    private void EnsureElapsedTimer()
    {
        if (_elapsedTimer is not null) return;
        _elapsedTimer = new System.Threading.Timer(_ =>
        {
            if (_disposed || _thinkingStartedAt is null) return;
            void Update()
            {
                if (_disposed || _thinkingStartedAt is null) return;
                ThinkingElapsedSeconds = (DateTimeOffset.UtcNow - _thinkingStartedAt.Value).TotalSeconds;
                if (_activeThinkingSegment is { } segment)
                    segment.ElapsedSeconds = ThinkingElapsedSeconds;
            }
            if (_syncContext is not null) _syncContext.Post(_ => Update(), null);
            else Update();
        }, null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
    }

    partial void OnThinkingChanged(string? value) => OnPropertyChanged(nameof(HasThinking));
    partial void OnRoleChanged(string value) => OnActionStateChanged();
    private void OnContentChanged(string? oldValue, string newValue)
    {
        _taskNotice = Role == ChatMessage.RoleUser ? TaskNotice.TryParse(newValue) : null;
        OnPropertyChanged(nameof(TaskNotification));
        OnPropertyChanged(nameof(IsTaskNotification));
        OnPropertyChanged(nameof(VisibleContent));
        if (ToolCalls.Count > 0 && newValue.LastIndexOf("</blockquote>", StringComparison.OrdinalIgnoreCase)
            > (oldValue?.LastIndexOf("</blockquote>", StringComparison.OrdinalIgnoreCase) ?? -1))
            ApplyServerToolMarkers(newValue);
        RebuildDisplayBlocks();
        OnActionStateChanged();
    }

    private void ApplyServerToolMarkers(string content)
    {
        if (!ToolCalls.Any(tool => tool.Origin == ToolCallOrigin.Arguments)
            || !content.Contains("data-tool-call", StringComparison.OrdinalIgnoreCase)) return;
        foreach (var marker in MolaGptMarkupSplitter.Split(content).Where(unit => unit.ToolCallId is not null
            && unit.StatusText is not null && unit.ToolVariant != MolaGptMarkupSplitter.Variant.None))
        {
            var tool = ToolCalls.FirstOrDefault(item => item.Id == marker.ToolCallId && item.Origin == ToolCallOrigin.Arguments);
            if (tool is null) continue;
            tool.Status = MolaGptMarkupSplitter.ToolPhase(marker, isFinal: false);
            if (marker.StatusText is { Length: > 0 } label) tool.Label = label;
            if (marker.ErrorText is { } error) tool.Detail = error;
        }
    }
    private void FreezeStreamContent()
    {
        if (_streamContent is null) return;
        _content = Content;
        _streamContent = null;
        if (DisplayBlocks.Count > 0 && DisplayBlocks[^1].IsText)
            DisplayBlocks[^1].Text = _content[_tailStart..];
    }

    partial void OnIsStreamingChanged(bool value)
    {
        if (!value && !IsRevealing) FreezeStreamContent();
        OnActionStateChanged();
    }
    partial void OnIsPendingChanged(bool value) => OnActionStateChanged();
    partial void OnWasStoppedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowStoppedNotice));
        OnActionStateChanged();
    }
    partial void OnFinishReasonChanged(string? value) => OnPropertyChanged(nameof(ShowOutputLimitNotice));
    partial void OnAttachmentsChanged(IReadOnlyList<AttachmentChip>? value) => OnPropertyChanged(nameof(HasAttachments));
    partial void OnSourcesChanged(IReadOnlyList<SourceReference>? value)
    {
        OnPropertyChanged(nameof(VisibleContent));
        OnPropertyChanged(nameof(HasSources));
        OnPropertyChanged(nameof(SourcesLabel));
        RebuildDisplayBlocks();
    }
    partial void OnUsageChanged(Usage? value)
    {
        OnPropertyChanged(nameof(HasResponseStats));
        NotifyTurnStatsChanged();
    }
    partial void OnModelLabelChanged(string? value)
    {
        OnPropertyChanged(nameof(HasResponseStats));
    }
    partial void OnRetryAttemptsChanged(IReadOnlyList<MessageAttempt>? value)
    {
        OnPropertyChanged(nameof(HasRetryBar));
        OnPropertyChanged(nameof(RetryCounter));
        PreviousAttemptCommand.NotifyCanExecuteChanged();
        NextAttemptCommand.NotifyCanExecuteChanged();
    }
    partial void OnRetryCurrentIndexChanged(int value)
    {
        OnPropertyChanged(nameof(RetryCounter));
        PreviousAttemptCommand.NotifyCanExecuteChanged();
        NextAttemptCommand.NotifyCanExecuteChanged();
    }
    partial void OnIsLatestAssistantChanged(bool value)
    {
        OnPropertyChanged(nameof(HasRetryBar));
        OnPropertyChanged(nameof(HasErrorAction));
        if (!value) IsWorkContinuationAvailable = false;
    }

    private void OnActionStateChanged()
    {
        OnPropertyChanged(nameof(HasActions));
        OnPropertyChanged(nameof(ShowStoppedNotice));
        OnPropertyChanged(nameof(ShowOutputLimitNotice));
    }

    private void RebuildDisplayBlocks()
    {
        DisplayRevision++;
        _plainTail = false;
        var next = new List<MessageDisplayBlockViewModel>();
        var content = Content;
        _streamContent = null;
        var cursor = 0;

        // Accumulator for a run of consecutive same-kind groupable tools. runName
        // holds the canonical group key (aliases collapsed), not the raw tool name.
        var run = new List<ToolCallViewModel>();
        string? runName = null;
        void FlushRun()
        {
            if (run.Count == 0) return;
            // A lone groupable tool renders as a normal single card; ≥2 merge.
            next.Add(run.Count == 1
                ? MessageDisplayBlockViewModel.ForTool(run[0])
                : MessageDisplayBlockViewModel.ForToolGroup(new ToolGroupViewModel(runName!, run.ToList())));
            run.Clear();
            runName = null;
        }

        var webCallMarkers = ToolCalls.Count > 0 && content.Contains("data-tool-call", StringComparison.OrdinalIgnoreCase)
            ? Regex.Matches(content, "data-tool-call\\s*=\\s*['\"](?<id>[^'\"]+)['\"]", RegexOptions.IgnoreCase)
            : null;
        bool IsEmbeddedDuplicate(ToolCallViewModel tool)
        {
            if (webCallMarkers is null) return false;
            if (webCallMarkers.Cast<Match>().Any(marker => marker.Groups["id"].Value == tool.Id)) return true;
            if (!tool.Id.StartsWith("cloud-tool-", StringComparison.Ordinal)) return false;
            Match? before = null;
            foreach (Match marker in webCallMarkers)
            {
                if (marker.Index < tool.ContentOffset) { before = marker; continue; }
                if (before is null || before.Groups["id"].Value != marker.Groups["id"].Value) return false;
                var start = content.LastIndexOf('<', before.Index);
                var end = content.IndexOf('>', before.Index);
                if (start < 0 || end < 0) return false;
                var name = Regex.Match(content[start..(end + 1)], "data-tool-name\\s*=\\s*['\"](?<name>[^'\"]+)['\"]", RegexOptions.IgnoreCase).Groups["name"].Value;
                return name == tool.Name || tool.Name == "web_fetch" && name is "steel_browser" or "browser";
            }
            return false;
        }

        foreach (var tool in ToolCalls.Where(tool => !IsEmbeddedDuplicate(tool))
                     .Cast<object>()
                     .Concat(ThinkingSegments)
                     .OrderBy(GetBlockContentOffset)
                     .ThenBy(GetBlockTimelineIndex))
        {
            var offset = Math.Clamp(GetBlockContentOffset(tool), cursor, content.Length);
            if (offset > cursor)
            {
                FlushRun(); // visible text between calls breaks a run
                next.Add(MessageDisplayBlockViewModel.ForText(ProcessCitationRefs(content[cursor..offset])));
            }
            if (tool is ToolCallViewModel toolCall)
            {
                if (toolCall.GroupKey is { } groupKey)
                {
                    if (runName is not null && !string.Equals(runName, groupKey, StringComparison.Ordinal))
                        FlushRun(); // a different groupable kind breaks the run
                    runName = groupKey;
                    run.Add(toolCall);
                }
                else
                {
                    FlushRun();
                    next.Add(MessageDisplayBlockViewModel.ForTool(toolCall));
                }
            }
            else if (tool is ThinkingSegmentViewModel thinking && IsThinkingSegmentVisible(thinking))
            {
                FlushRun();
                next.Add(MessageDisplayBlockViewModel.ForThinking(thinking));
            }
            cursor = offset;
        }

        FlushRun();
        if (cursor < content.Length)
        {
            var tail = content[cursor..];
            _tailStart = cursor;
            _plainTail = !tail.Contains('<');
            next.Add(MessageDisplayBlockViewModel.ForText(ProcessCitationRefs(tail)));
        }

        SyncDisplayBlocks(next);

        // The placeholder goes when there is something to replace it with, not
        // when the first byte lands. Those are not the same moment: a turn whose
        // first delta is a newline (common) or a not-yet-closed hidden marker
        // draws nothing, and tearing the pill down on arrival left the answer a
        // blank gap under the model name until real text showed up — which for a
        // reasoning model is the whole thinking phase.
        if (IsPending && HasVisibleOutput && !IsStopPending) StopPending();
    }

    /// <summary>
    /// Whether the transcript would draw anything for this message yet.
    ///
    /// Whitespace and zero-width characters cannot replace the pending indicator.
    /// Tool cards and reasoning cards are structural — they are on screen the
    /// moment they exist.
    /// </summary>
    private bool HasVisibleOutput
    {
        get
        {
            foreach (var block in DisplayBlocks)
            {
                if (block.Tool is not null || block.ToolGroup is not null || block.Thinking is not null)
                    return true;
                if (block.IsText && block.Text!.Any(ch => !char.IsWhiteSpace(ch) && ch != '\u200B' && ch != '\uFEFF'))
                    return true;
            }
            return false;
        }
    }

    private void SyncDisplayBlocks(IReadOnlyList<MessageDisplayBlockViewModel> next)
    {
        var common = Math.Min(DisplayBlocks.Count, next.Count);
        for (var i = 0; i < common; i++)
        {
            if (DisplayBlocks[i].TryUpdateFrom(next[i])) continue;
            DisplayBlocks[i] = next[i];
        }

        while (DisplayBlocks.Count > next.Count)
            DisplayBlocks.RemoveAt(DisplayBlocks.Count - 1);

        for (var i = DisplayBlocks.Count; i < next.Count; i++)
            DisplayBlocks.Add(next[i]);
    }

    private static bool IsThinkingSegmentVisible(ThinkingSegmentViewModel thinking)
    {
        var source = thinking.Source;
        if (string.IsNullOrWhiteSpace(source)) return false;

        // Every marker that can hide a segment opens with '<', and ordinary
        // reasoning contains none. Reasoning is also the longest text in a turn,
        // so the fast path is what stops four regex passes over tens of
        // thousands of characters from running on the streaming path.
        if (!source.Contains('<')) return true;

        var visible = ImageGenDsAnalysisRegex().Replace(source, string.Empty);
        visible = HiddenDsAnalysisRegex().Replace(visible, string.Empty);
        visible = EmptyDsAnalysisRegex().Replace(visible, string.Empty);
        visible = HtmlCommentRegex().Replace(visible, string.Empty);
        return visible.Any(ch => !char.IsWhiteSpace(ch) && ch != '\u200B' && ch != '\uFEFF');
    }

    private ThinkingSegmentViewModel CreateThinkingSegment()
        => CreateThinkingSegmentAt(Content.Length + _pacer.PendingAnswerLength);

    private ThinkingSegmentViewModel CreateThinkingSegmentAt(int contentOffset)
    {
        _activeThinkingHasToolMarker = false;
        var segment = new ThinkingSegmentViewModel
        {
            ContentOffset = Math.Max(0, contentOffset),
            TimelineIndex = _nextDisplaySequence++,
            IsThinking = true,
            ElapsedSeconds = ThinkingElapsedSeconds
        };
        ThinkingSegments.Add(segment);
        return segment;
    }

    public void RestoreThinkingSegments(IReadOnlyList<ThinkingSegmentDelta> segments)
    {
        ThinkingSegments.Clear();
        _activeThinkingSegment = null;
        foreach (var item in segments)
        {
            ThinkingSegments.Add(new ThinkingSegmentViewModel
            {
                Source = item.Source,
                ContentOffset = item.ContentOffset,
                TimelineIndex = item.TimelineIndex ?? _nextDisplaySequence++,
                IsThinking = false,
                IsExpanded = !AutoCollapseThinkingOnComplete,
                ElapsedSeconds = item.ElapsedSeconds
            });
            AdvanceNextDisplaySequence(ThinkingSegments[^1].TimelineIndex);
        }
        RebuildDisplayBlocks();
    }

    private void AdvanceNextDisplaySequence(int usedIndex)
    {
        if (_nextDisplaySequence <= usedIndex)
            _nextDisplaySequence = usedIndex + 1;
    }

    private static int GetBlockContentOffset(object block) => block switch
    {
        ToolCallViewModel tool => Math.Max(0, tool.ContentOffset),
        ThinkingSegmentViewModel thinking => Math.Max(0, thinking.ContentOffset),
        _ => 0
    };

    private static int GetBlockTimelineIndex(object block) => block switch
    {
        ToolCallViewModel tool => tool.TimelineIndex,
        ThinkingSegmentViewModel thinking => thinking.TimelineIndex,
        _ => 0
    };

    private string ProcessCitationRefs(string source)
    {
        if (source.Length == 0 || !source.Contains("<ref", StringComparison.OrdinalIgnoreCase))
            return source;

        var sources = Sources ?? Array.Empty<SourceReference>();
        return RefTagRegex().Replace(source, match =>
        {
            var inner = match.Groups["inner"].Success ? match.Groups["inner"].Value : string.Empty;
            if (sources.Count == 0) return inner;

            var attrs = match.Groups["attrs"].Success
                ? match.Groups["attrs"].Value
                : match.Groups["attrs2"].Value;
            var sourceMatch = RefSourceRegex().Match(attrs);
            if (!sourceMatch.Success) return inner;

            var links = new List<string>();
            foreach (var id in ParseSourceIds(sourceMatch.Groups["value"].Value))
            {
                var sourceRef = sources.FirstOrDefault(item => item.Id == id);
                if (sourceRef is null) continue;

                var url = string.IsNullOrWhiteSpace(sourceRef.Url)
                    ? "#"
                    : sourceRef.Url.Replace(")", "%29", StringComparison.Ordinal)
                        .Replace("|", "%7C", StringComparison.Ordinal);
                // Link text is the bare number, which is what a reader looking at
                // the raw markdown sees; the renderer replaces it with the source
                // pill and reads the rest out of the link title.
                links.Add($"[{id}]({url} \"{sourceRef.Pack()}\")");
            }

            // Concatenated, with nothing between them: one <ref> naming three
            // sources is one citation, and the renderer folds this run of links
            // back into a single pill with a "+2" on it. A separator here — even
            // a space — would be a place the fold could break.
            return links.Count == 0 ? inner : string.Concat(links) + inner;
        });
    }

    private static IReadOnlyList<int> ParseSourceIds(string value)
    {
        var result = new List<int>();
        var seen = new HashSet<int>();
        // Quotes are separators, not delimiters: the value arrives with whatever the
        // model wrote around it, including unmatched and fullwidth ones. Anything that
        // still is not a number after splitting is dropped by the TryParse below.
        foreach (var part in value.Split(
            [',', '，', '|', ' ', '\t', '\r', '\n', '"', '\'', '“', '”', '＂', '‘', '’', '/'],
            StringSplitOptions.RemoveEmptyEntries))
        {
            var range = Regex.Match(part, @"^(\d+)\s*[-~—]\s*(\d+)$");
            if (range.Success
                && int.TryParse(range.Groups[1].Value, out var start)
                && int.TryParse(range.Groups[2].Value, out var end))
            {
                for (var id = Math.Min(start, end); id <= Math.Max(start, end); id++)
                    if (seen.Add(id)) result.Add(id);
                continue;
            }

            if (int.TryParse(part, out var single) && seen.Add(single))
                result.Add(single);
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _elapsedTimer?.Dispose();
        _elapsedTimer = null;
        _pendingTimer?.Dispose();
        _pendingTimer = null;
        _paceTimer?.Dispose();
        _paceTimer = null;
        _paceClock.Reset();
    }
}

/// <summary>One saved version of an assistant turn, cycled through by the
/// version switcher.</summary>
/// <param name="WasStopped">Whether the user cut this version short. Travels with
/// the attempt so switching back to it still explains why it is empty, instead of
/// showing a blank bubble.</param>
/// <param name="FinishReason">How the provider ended this version; see
/// <see cref="MessageViewModel.FinishReason"/>. Per attempt for the same reason as
/// <paramref name="WasStopped"/>.</param>
public sealed record MessageAttempt(
    string Content,
    string? ModelLabel,
    Usage? Usage,
    IReadOnlyList<SourceReference>? Sources,
    bool WasStopped = false,
    string? Thinking = null,
    IReadOnlyList<ThinkingSegmentDelta>? ThinkingSegments = null,
    IReadOnlyList<ToolCallDelta>? ToolCalls = null,
    double? FirstTokenSeconds = null,
    double? GenerationSeconds = null,
    string? PersonaId = null,
    string? PersonaName = null,
    string? FinishReason = null,
    JsonObject? Subagents = null,
    ChatRequestError? Error = null,
    string? RoutesModelKey = null,
    string? RoutesModelName = null);
/// <summary>
/// Lightweight representation of a sent attachment, kept on the message
/// view-model after the original <see cref="MolaGPT.Core.Models.Attachment"/>
/// (with full <see cref="byte"/> array) has been released.
///
/// Persisted in message meta as <c>{ filename, label, thumbnailUrl, localName,
/// mime }</c>. Three preview/reload paths:
///   - <see cref="Bytes"/> — in-memory only, set right after sending so the
///     just-sent image previews without a disk round-trip;
///   - <see cref="LocalName"/> — BYOK images are content-addressed into the
///     local <c>AttachmentStore</c>; survives reload (bytes re-read from disk);
///   - <see cref="ThumbnailUrl"/> — MolaGPT-account images carry a server URL.
/// </summary>
public sealed record AttachmentChip(string FileName, string Label, string? ThumbnailUrl = null)
{
    public byte[]? Bytes { get; init; }

    /// <summary>Relative file name in the local AttachmentStore (BYOK attachments).
    /// Null for MolaGPT-account images (which use <see cref="ThumbnailUrl"/>).</summary>
    public string? LocalName { get; init; }

    /// <summary>MIME type, persisted so reloaded bytes can be re-encoded as a
    /// data URL for the wire without re-sniffing.</summary>
    public string? MimeType { get; init; }

    /// <summary>Explicit kind. Null on chips persisted before this field existed,
    /// where <see cref="IsImage"/> falls back to inference. Files carry a
    /// LocalName too now, so the old "has a local copy ⇒ image" rule cannot be
    /// used any more.</summary>
    public AttachmentKind? Kind { get; init; }

    /// <summary>Workspace-relative path of the BYOK file copy, so later turns
    /// keep pointing the model at the same file instead of copying it again.</summary>
    public string? WorkspacePath { get; init; }

    /// <summary>Workspace-relative path of the extracted-text sidecar written for
    /// documents too large to inline whole.</summary>
    public string? ExtractedTextPath { get; init; }

    /// <summary>Runtime-only: the bytes could not be loaded when building the last
    /// request. Surfaced in the chip so the user sees the same gap the model was
    /// told about. Not persisted — it is re-derived on every send.</summary>
    public bool IsUnavailable { get; init; }

    /// <summary>Secondary chip line. Carries the unavailable state so a lost
    /// attachment is visible in the bubble, not only in the request.</summary>
    public string StatusLabel => IsUnavailable ? $"{Label} · 不可用" : Label;

    public bool IsImage => Kind switch
    {
        AttachmentKind.Image => true,
        AttachmentKind.File => false,
        _ => Bytes is { Length: > 0 }
             || !string.IsNullOrEmpty(ThumbnailUrl)
             || string.Equals(Label, "图片", StringComparison.Ordinal)
    };

    public bool HasInlinePreview =>
        IsImage
        && (Bytes is { Length: > 0 }
            || !string.IsNullOrEmpty(LocalName)
            || !string.IsNullOrEmpty(ThumbnailUrl));
}
public sealed record ThinkingSegmentDelta(string Source, int ContentOffset, double ElapsedSeconds = 0, int? TimelineIndex = null);

public sealed partial class MessageDisplayBlockViewModel : ObservableObject
{
    private MessageDisplayBlockViewModel(string? text, ToolCallViewModel? tool, ThinkingSegmentViewModel? thinking)
    {
        _text = text;
        Tool = tool;
        Thinking = thinking;
    }

    private string? _text;
    private StringBuilder? _stream;
    private int _start;
    public string? Text
    {
        get => _text ??= _stream?.ToString(_start, _stream.Length - _start);
        set
        {
            if (_stream is null && _text == value) return;
            _stream = null;
            _text = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsText));
        }
    }

    internal void SetStreamText(StringBuilder stream, int start)
    {
        _stream = stream;
        _start = start;
        _text = null;
        OnPropertyChanged(nameof(Text));
    }

    public string? StreamingSuffix(int offset)
    {
        if (_stream is null || offset < 0 || offset >= _stream.Length - _start) return null;
        return _stream.ToString(_start + offset, _stream.Length - _start - offset);
    }

    public ToolCallViewModel? Tool { get; }
    public ToolGroupViewModel? ToolGroup { get; }
    public ThinkingSegmentViewModel? Thinking { get; }
    public bool IsText => _stream is not null || _text is { Length: > 0 };
    public bool IsTool => Tool is not null;
    public bool IsToolGroup => ToolGroup is not null;
    public bool IsThinking => Thinking is not null;

    public bool TryUpdateFrom(MessageDisplayBlockViewModel next)
    {
        if (IsText && next.IsText)
        {
            Text = next.Text;
            return true;
        }

        if (Tool is not null && ReferenceEquals(Tool, next.Tool))
            return true;

        // Same-identity tool group: reconcile its rows in place (keep the group
        // VM instance, only refresh items/header) so the streaming group card
        // doesn't flicker on every delta.
        if (ToolGroup is not null && next.ToolGroup is not null
            && string.Equals(ToolGroup.Name, next.ToolGroup.Name, StringComparison.Ordinal))
        {
            ToolGroup.SyncFrom(next.ToolGroup);
            return true;
        }

        if (Thinking is not null && ReferenceEquals(Thinking, next.Thinking))
            return true;

        return false;
    }

    public static MessageDisplayBlockViewModel ForText(string text) => new(text, null, null);
    public static MessageDisplayBlockViewModel ForTool(ToolCallViewModel tool) => new(null, tool, null);
    public static MessageDisplayBlockViewModel ForThinking(ThinkingSegmentViewModel thinking) => new(null, null, thinking);
    public static MessageDisplayBlockViewModel ForToolGroup(ToolGroupViewModel group) => new(group);

    private MessageDisplayBlockViewModel(ToolGroupViewModel group)
    {
        ToolGroup = group;
    }
}

/// <summary>
/// A run of consecutive same-type file-operation tool calls (read_file /
/// glob_files / grep_files) rendered as one collapsible group card: header with
/// op label + count + aggregate status, one row per call. Header props recompute
/// via <see cref="Refresh"/> on every rebuild (RebuildDisplayBlocks runs on each
/// tool delta), so no per-item subscription is needed — rows bind directly to
/// the reference-stable ToolCallViewModels.
/// </summary>
public sealed partial class ToolGroupViewModel : ObservableObject
{
    public ToolGroupViewModel(string name, IReadOnlyList<ToolCallViewModel> items)
    {
        Name = name;
        foreach (var item in items)
            Items.Add(item);
    }

    public string Name { get; }
    public ObservableCollection<ToolCallViewModel> Items { get; } = new();

    public string IconGlyph => ToolCallViewModel.IconGlyphFor(Name);
    public string Label => Name == SubagentTool.ToolName
        ? $"{(IsRunning ? "派发" : "已派发")} {Count} 个子代理"
        : ToolCallViewModel.LabelFor(Name);
    public int Count => Items.Count;

    public string CountText => Name switch
    {
        SubagentTool.ToolName => string.Empty,
        ToolCallViewModel.SkillLoadKey => $"{Count} 个技能",
        "read_file" => $"{Count} 个文件",
        "glob_files" => $"{Count} 次查找",
        "grep_files" => $"{Count} 次搜索",
        "web_search" => $"{Count} 次搜索",
        "web_fetch" => $"{Count} 个网页",
        "browser" or ToolCallViewModel.ComputerUseKey => $"{Count} 步操作",
        MemoryTools.RecallToolName => $"{Count} 次检索",
        MemoryTools.WriteToolName => $"{Count} 次更新",
        _ => $"{Count} 次"
    };
    public bool HasCountText => CountText.Length > 0;

    private int DoneCount => Items.Count(i => i.IsCompleted || i.ComputerStatus is not null);
    private int ErrorCount => Items.Count(i => i.IsError);
    private int PendingCount => Items.Count(i => !i.IsCompleted && !i.IsError && i.ComputerStatus is null);

    public bool IsRunning => PendingCount > 0;
    public bool IsError => PendingCount == 0 && ErrorCount > 0;
    public bool IsCompleted => PendingCount == 0 && ErrorCount == 0 && Items.All(i => i.ComputerStatus is null);

    public static string ComputerGroupStatus(IReadOnlyList<ToolCallViewModel> items)
    {
        var failed = items.Count(i => i.IsError);
        var pending = items.Count(i => i.ComputerStatus == ComputerUseOutcome.Unverified);
        if (failed > 0) return pending > 0 ? $"{failed} 步失败，{pending} 步待核对" : $"{failed} 步失败";
        if (pending > 0) return $"{pending} 步待核对";
        return items.Any(i => i.ComputerStatus is not null) ? $"{items.Count} 步操作" : $"{items.Count} 步完成";
    }

    public string StatusText =>
        IsRunning ? $"{DoneCount}/{Count}"
        : Name == ToolCallViewModel.ComputerUseKey ? ComputerGroupStatus(Items)
        : ErrorCount > 0 ? $"{ErrorCount} 失败"
        : Name == SubagentTool.ToolName ? "已完成"
        : $"{Count} 步完成";

    /// <summary>Reconcile this (kept) group's rows to match a freshly built one,
    /// touching only what changed, then refresh the header.</summary>
    public void SyncFrom(ToolGroupViewModel next)
    {
        for (var i = 0; i < next.Items.Count; i++)
        {
            if (i < Items.Count)
            {
                if (!ReferenceEquals(Items[i], next.Items[i]))
                    Items[i] = next.Items[i];
            }
            else
            {
                Items.Add(next.Items[i]);
            }
        }
        while (Items.Count > next.Items.Count)
            Items.RemoveAt(Items.Count - 1);

        Refresh();
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(HasCountText));
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(StatusText));
    }
}

public sealed partial class ThinkingSegmentViewModel : ObservableObject
{
    [ObservableProperty] private string _source = string.Empty;
    [ObservableProperty] private bool _isThinking;
    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty] private double _elapsedSeconds;

    public int ContentOffset { get; set; }
    public int TimelineIndex { get; set; }

    public void Append(string delta)
    {
        if (!string.IsNullOrEmpty(delta))
            Source += delta;
    }
}

public sealed partial class TaskCardItem(string label, string? taskState, string? detail, string? taskId = null)
    : ObservableObject
{
    public string Label { get; } = label;
    public string? Detail { get; } = detail;
    public string? TaskId { get; } = taskId;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))]
    private string? _taskState = taskState;
    public string Status => ToolCallViewModel.CardStatus(TaskState);
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

public sealed partial class ToolCallViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions DisplayJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string Id { get; }
    [ObservableProperty] private string _name;
    public int ContentOffset { get; set; }
    public int TimelineIndex { get; set; }
    public ToolCallOrigin Origin { get; private set; }

    [ObservableProperty] private string _status = "preparing";
    [ObservableProperty] private string _label;
    [ObservableProperty] private string? _summary;
    [ObservableProperty] private string? _detail;
    [ObservableProperty] private string? _argumentsJson;
    [ObservableProperty] private string? _resultPreviewJson;
    [ObservableProperty] private string? _provider;
    [ObservableProperty] private ToolArgsView _argsView = ToolArgsView.Empty;
    private bool _resultFailed;
    public string? ComputerStatus { get; private set; }
    private string? _cardResultLabel;
    private string? _cardResultModel;
    private string? _cardResultAgentId;
    private string? _cardResultOutput;
    private IReadOnlyList<TaskCardItem> _cardItems = [];

    public ToolCallViewModel(string id, string name)
    {
        Id = id;
        _name = name;
        _label = ToolLabelFor(name);
    }

    public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
    public bool HasProvider => !string.IsNullOrWhiteSpace(Provider);
    public bool HasArguments => !string.IsNullOrWhiteSpace(ArgumentsJson);
    public bool HasResultPreview => !string.IsNullOrWhiteSpace(ResultPreviewJson);

    /// <summary>
    /// Whether to show the raw-JSON "输入参数" fold. Built-in tools already render
    /// their arguments as a tailored body (Python code, search chips, url/path/kv),
    /// so the JSON fold would be redundant — only generic / third-party (MCP) tools
    /// fall back to it.
    /// </summary>
    public bool ShowArgumentsFold => HasArguments && !IsKnownBuiltInTool;

    /// <summary>A row of an external agent, which shows what the tool printed as text
    /// instead of the raw result.</summary>
    public bool IsAgentTool => Name.StartsWith("agent_", StringComparison.Ordinal);
    private bool _isPlainResult;
    public bool ShowResultFold => HasResultPreview && !IsAgentTool && !_isPlainResult;
    public string? AgentOutput => !IsAgentTool && !_isPlainResult ? null
        : !string.IsNullOrEmpty(_cardResultOutput) ? _cardResultOutput
        : _exitCode is { } code and not 0 ? $"退出码 {code}" : null;
    public bool HasAgentOutput => AgentOutput is not null;
    public IReadOnlyList<AgentFileChangeViewModel> FileChanges { get; private set; } = [];
    public bool HasFileChanges => FileChanges.Count > 0;
    private long? _exitCode;
    public string? DisplayArgumentsJson => FormatDisplayJson(ArgumentsJson);
    public string? DisplayResultPreviewJson => FormatDisplayJson(ResultPreviewJson);
    public bool IsCompleted => ComputerStatus is null && Status.Equals("completed", StringComparison.OrdinalIgnoreCase) && !_resultFailed;
    public bool IsError => ComputerStatus is null && (Status.Equals("error", StringComparison.OrdinalIgnoreCase)
                           || Status.Equals("failed", StringComparison.OrdinalIgnoreCase) || _resultFailed);
    public bool IsInFlight => Status is "preparing" or "running";

    /// <summary>When the call was first seen under way (<see cref="System.Diagnostics.Stopwatch"/>
    /// ticks); null for one that arrived finished.</summary>
    public long? InFlightSince { get; private set; }
    public bool IsSearch => Name.Equals("search_web", StringComparison.OrdinalIgnoreCase)
                            || Name.Equals("web_search", StringComparison.OrdinalIgnoreCase);
    public bool IsUserQuestion => Name == UserQuestionDefaults.ToolName;
    public UserQuestionReview? QuestionReview { get; private set; }
    public bool HasQuestionReview => QuestionReview is not null;

    private void RefreshQuestionReview()
    {
        if (!IsUserQuestion && QuestionReview is null) return;
        var review = IsUserQuestion && IsCompleted && HasResultPreview
            ? UserQuestionHistory.Read(ArgumentsJson ?? string.Empty, Status, ResultPreviewJson)
            : null;
        QuestionReview = review is { Items.Count: > 0 } ? review : null;
        OnPropertyChanged(nameof(QuestionReview));
        OnPropertyChanged(nameof(HasQuestionReview));
        OnPropertyChanged(nameof(HeaderArgPreview));
        OnPropertyChanged(nameof(HasHeaderArgPreview));
        OnPropertyChanged(nameof(StatusText));
    }

    public bool IsMemoryTool => Name is MemoryTools.RecallToolName or MemoryTools.WriteToolName;
    public bool IsGenericTool => !IsSearch;

    /// <summary>
    /// True for tools we render with a tailored compact body (Python code,
    /// search chips, url/path/text/kv chips). Generic / third-party (MCP) tools
    /// fall back to the JSON folds. Drives which body the card shows.
    /// </summary>
    public bool IsKnownBuiltInTool => Name switch
    {
        "search_web" or "web_search" => true,
        "web_fetch" or "steel_browser" => true,
        "browser" => true,
        "execute_python_code" => true,
        "view_image" or "analyze_image" => true,
        "generate_image" => true,
        UserQuestionDefaults.ToolName => true,
        "read_file" => true,
        "glob_files" => true,
        "grep_files" => true,
        SubagentTool.ToolName or TaskTools.StatusToolName or TaskTools.StopToolName => true,
        "send_agent_message" or "followup_agent" or "wait_agents" => true,
        AgentTools.Command or AgentTools.Edit or AgentTools.Task or AgentTools.Todo or AgentTools.Mode => true,
        _ => false
    };

    /// <summary>The read-only file tools, which we group when called back to back.</summary>
    public static bool IsFileOperationTool(string name) =>
        name is "read_file" or "glob_files" or "grep_files";

    public bool IsFileOperation => IsFileOperationTool(Name);

    /// <summary>
    /// Synthetic group key for skill reads. Not a tool name — no model ever emits
    /// it — but it flows through the same label/glyph/count switches as the real
    /// ones, so the group card needs no special case.
    /// </summary>
    public const string SkillLoadKey = "load_skill";
    public const string ComputerUseKey = "computer_use";

    /// <summary>
    /// The skill this call is opening, or null when it is an ordinary read.
    ///
    /// These are two different events to a user, and collapsing them is what the
    /// old card did: "读取文件 · 3 个文件" over a path they have never seen reads
    /// as the model rummaging through their disk, when in fact it is fetching a
    /// manual this app handed it. Naming it also makes the skill visible at all —
    /// otherwise the only evidence a skill took effect is that the answer got
    /// better.
    ///
    /// Scoped to <c>read_file</c> on purpose. A glob or grep inside a skill folder
    /// is browsing, not loading, and the agent-bridge <c>Read</c> works on the
    /// user's own repos, where a <c>skills/</c> folder would be theirs, not ours.
    /// A skill opened from inside Python code is not detected either — the args
    /// are a code blob, and guessing at its intent would mislabel more than it
    /// catches.
    /// </summary>
    private bool _partialSkillRead;
    public string? SkillName =>
        !_partialSkillRead && Name.Equals("read_file", StringComparison.OrdinalIgnoreCase)
        && ArgsView.IsPathPrimary
        && SkillManager.TryGetSkillFromPath(ArgsView.PrimaryArg!.Value, out var skill)
            ? skill
            : null;

    public bool IsSkillLoad => SkillName is not null;

    public bool IsTaskLogRead => Name is "read_file" or "Read"
        && ArgsView.IsPathPrimary && TaskLogParts(ArgsView.PrimaryArg!.Value) is not null;
    public bool IsTaskCard => IsTaskLogRead || Name is
        SubagentTool.ToolName or "send_agent_message" or "followup_agent" or "wait_agents"
        or TaskTools.StatusToolName or TaskTools.StopToolName;
    public string TaskCardSubtitle => IsTaskLogRead
        ? string.Join(" · ", TaskLogParts(ArgsView.PrimaryArg!.Value)!)
        : string.Join(" · ", new[] { _cardResultLabel, _cardResultModel, _cardResultAgentId }
            .Where(s => !string.IsNullOrWhiteSpace(s)));
    public bool HasTaskCardSubtitle => !string.IsNullOrWhiteSpace(TaskCardSubtitle);
    public string? TaskCardInput => IsTaskLogRead ? null : ArgsView.PrimaryArg?.Value;
    public bool HasTaskCardInput => !string.IsNullOrWhiteSpace(TaskCardInput);
    public IReadOnlyList<TaskCardItem> TaskCardItems => _cardItems;
    public bool HasTaskCardItems => _cardItems.Count > 0;
    public string? TaskCardOutput => _cardResultOutput;
    public bool HasTaskCardOutput => !string.IsNullOrWhiteSpace(_cardResultOutput);
    public string? TaskCardTaskStatus => BackgroundTaskId is not null ? TaskState : null;
    public bool HasTaskCardTaskStatus => TaskCardTaskStatus is not null;
    public string TaskCardTaskStatusText => TaskCardTaskStatus switch
    {
        "running" => "运行中",
        "completed" => "任务完成",
        "failed" => "任务失败",
        "cancelled" => "已停止",
        "interrupted" => "已中断",
        _ => string.Empty
    };

    private static string[]? TaskLogParts(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 2 < parts.Length; i++)
            if (parts[i] == ".tasks" && parts[i + 1].StartsWith("run-", StringComparison.Ordinal)
                && parts[i + 2] is "stdout.log" or "stderr.log" && i + 2 == parts.Length - 1)
                return [parts[i + 1], parts[i + 2]];
        return null;
    }

    /// <summary>What the card actually shows. <see cref="Label"/> stays the tool's
    /// own name so nothing else has to know about skills.</summary>
    public string DisplayLabel => IsTaskLogRead ? "任务输出" : IsSkillLoad
        ? LabelFor(SkillLoadKey)
        : IsMemoryTool || IsTaskCard
            ? LabelFor(Name)
            : Label;
    public string DisplayIconGlyph => IsTaskLogRead ? "\uE916" : IsSkillLoad ? IconGlyphFor(SkillLoadKey) : IconGlyph;

    /// <summary>
    /// Canonical grouping key for tools we merge into one card when called back to
    /// back, or null for tools that always stand alone. Aliases collapse to a
    /// single key so a run holds together even if the backend alternates names
    /// within a turn (search_web/web_search → "web_search",
    /// web_fetch/steel_browser → "web_fetch"). The read-only file tools group
    /// under their own names. Only same-key tools merge, so a search run and a
    /// fetch run stay two separate cards.
    /// </summary>
    public static string? GroupKeyFor(string name) => name switch
    {
        SkillLoadKey => SkillLoadKey,
        "read_file" => "read_file",
        "glob_files" => "glob_files",
        "grep_files" => "grep_files",
        "search_web" or "web_search" => "web_search",
        "web_fetch" or "steel_browser" => "web_fetch",
        // A browser task is navigate → snapshot → click → snapshot …: a dozen
        // calls that are one errand. They group like the file reads do.
        "browser" => "browser",
        _ when ComputerUseOptions.TryStripPrefix(name, out _) => ComputerUseKey,
        SubagentTool.ToolName => SubagentTool.ToolName,
        MemoryTools.RecallToolName => MemoryTools.RecallToolName,
        MemoryTools.WriteToolName => MemoryTools.WriteToolName,
        _ => null
    };

    /// <summary>Skill loads form their own run: absorbed into a "读取文件 · 3 个文件"
    /// card they would be invisible again, which is the thing this exists to fix.</summary>
    public string? GroupKey => IsSkillLoad ? SkillLoadKey : IsTaskLogRead ? null : GroupKeyFor(Name);
    public bool IsGroupable => GroupKey is not null;

    /// <summary>
    /// One-line argument preview shown in the collapsed header, right after the
    /// label (e.g. <c>"勒古恩 生平" +2</c> for search, a url/path/code head, or
    /// the first key-value). Empty when there is nothing terse to show.
    /// Derived from <see cref="ArgsView"/> (built from the FULL arguments JSON),
    /// so it is reliable even though the result preview is truncated upstream.
    /// </summary>
    public string HeaderArgPreview => BuildHeaderArgPreview();
    public bool HasHeaderArgPreview => !string.IsNullOrEmpty(HeaderArgPreview);

    private const int HeaderArgMaxLength = 48;

    private string BuildHeaderArgPreview()
    {
        if (QuestionReview is { } review) return $"{review.Items.Count} 题";
        if (ComputerUseOptions.TryStripPrefix(Name, out _)) return string.Empty;
        var view = ArgsView;
        if (Name == AgentTools.Edit)
            return FileChanges.Count switch
            {
                0 => string.Empty,
                1 => FileChanges[0] is var file ? $"{Clip(file.FileName, HeaderArgMaxLength)}  {file.AddedText} {file.RemovedText}" : string.Empty,
                var count => $"{count} 个文件"
            };
        if (Name == AgentTools.Mode)
        {
            var values = view.KeyValueArgs?.ToDictionary(item => item.Key, item => item.Value) ?? [];
            var mode = values.GetValueOrDefault("mode") switch
            {
                nameof(ToolPermissionMode.FullAccess) => "完全权限",
                nameof(ToolPermissionMode.AutoReview) => "自动审批",
                _ => "按需审批"
            };
            return values.ContainsKey("from") ? $"下一轮切换为{mode}" : $"已切换为{mode}";
        }
        if (Name == AgentTools.Todo && Detail is { } todos)
            return $"{todos.Split('\n').Count(line => line.StartsWith('✓'))}/{todos.Split('\n').Length}";

        // "加载技能 · browser-use" beats the absolute path it came from: the path
        // is ours, not something the user picked, and the name is the only part
        // they can act on.
        if (IsTaskLogRead) return TaskLogParts(ArgsView.PrimaryArg!.Value)![1];
        if (IsTaskCard && HasTaskCardSubtitle) return Clip(TaskCardSubtitle, HeaderArgMaxLength);
        if (Name == SubagentTool.WaitToolName
            && view.KeyValueArgs?.FirstOrDefault(item => item.Key == "timeout_seconds") is { } timeout)
            return $"最多等待 {timeout.Value} 秒";
        if (SkillName is { Length: > 0 } skill) return skill;

        if (view.HasSearchQueries)
        {
            var queries = view.SearchQueries!;
            var first = queries[0].Text;
            var preview = Quote(Clip(first, HeaderArgMaxLength));
            return queries.Count > 1 ? $"{preview} +{queries.Count - 1}" : preview;
        }

        if (view.HasCodeArg)
        {
            var firstLine = (view.CodeArg!.Code ?? string.Empty)
                .Replace("\r", string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
            return firstLine is null ? string.Empty : Clip(firstLine.Trim(), HeaderArgMaxLength);
        }

        if (view.HasPrimaryArg)
            return Clip(view.PrimaryArg!.Value, HeaderArgMaxLength);

        if (view.HasKeyValueArgs)
        {
            var kv = view.KeyValueArgs![0];
            return $"{kv.Key}: {Clip(kv.Value, HeaderArgMaxLength - kv.Key.Length - 2)}";
        }

        return string.Empty;
    }

    private static string Clip(string value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var single = value.Replace('\n', ' ').Replace('\r', ' ').Trim();
        if (max < 1) max = 1;
        return single.Length <= max ? single : single[..max].TrimEnd() + "…";
    }

    private static string Quote(string value) => $"\"{value}\"";

    public string IconGlyph => IconGlyphFor(Name);
    public static string IconGlyphFor(string name) => name switch
    {
        SkillLoadKey => "\uE736", // an open book, vs. read_file's single page
        "search_web" or "web_search" => "\uE721",
        "web_fetch" or "steel_browser" => "\uE774",
        "browser" => "\uE774",
        _ when ComputerUseOptions.TryStripPrefix(name, out _) => "\uE770",
        "execute_python_code" => "\uE943",
        "read_file" => "\uE8A5",
        "glob_files" => "\uE8B7",
        "grep_files" => "\uE773",
        MemoryTools.RecallToolName or MemoryTools.WriteToolName => "\uE81C",
        SubagentTool.ToolName => "\uE716",
        "send_agent_message" => "\uE8F2",
        "followup_agent" => "\uE716",
        "wait_agents" => "\uE916",
        TaskTools.StatusToolName => "\uE916",
        TaskTools.StopToolName => "\uE71A",
        AgentTools.Command => "\uE756",
        AgentTools.Edit => "\uE70F",
        AgentTools.Task => "\uE716",
        AgentTools.Todo => "\uE73A",
        AgentTools.Mode => "\uEA18",
        _ => "\uE90F"
    };
    private string? _approvalNote;
    public string? ApprovalNote => _approvalNote;
    public bool HasApprovalNote => !string.IsNullOrEmpty(_approvalNote);

    private string? _activity;

    public bool IsReviewing => Status == "running" && _activity is ToolActivity.Reviewing or ToolActivity.ReviewingExtended;

    public string StatusText => Status == "running" && _activity == ToolActivity.Reviewing ? "自动审批中"
        : Status == "running" && _activity == ToolActivity.ReviewingExtended ? "自动审批耗时较长"
        : ComputerStatus is not null ? ComputerStatus : IsError ? "失败" : Name == "send_agent_message" && IsCompleted
        ? "已入队" : Status switch
        {
            "running" when Name == UserQuestionDefaults.ToolName => "等待回答",
            "completed" when IsUserQuestion => QuestionReview?.Source switch
            {
                "timeout" => "已超时",
                "desktop" or "phone" when QuestionReview.Items.All(i => i.Status == UserQuestionAnswerStatus.Skipped) => "已跳过",
                "desktop" or "phone" when QuestionReview.Items.All(i => i.Status == UserQuestionAnswerStatus.Delegated) => "已委托",
                "desktop" or "phone" when QuestionReview.Items.Any(i => i.IsAnswered) => "已回答",
                _ => "已处理"
            },
            "cancelled" when Name == UserQuestionDefaults.ToolName => "已取消",
            "interrupted" when Name == UserQuestionDefaults.ToolName => "已中断",
            "preparing" => "准备调用",
            "running" => "运行中",
            "completed" => "已完成",
            "cancelled" when IsAgentTool => "已中断",
            "cancelled" => "已停止",
            "declined" => "已拒绝",
            "info" when Name == AgentTools.Mode => string.Empty,
            "info" => "信息",
            "error" => "出错",
            "failed" => "失败",
            _ => Status
        };
    public string GroupStatusText => Name == SubagentTool.ToolName && HasTaskCardTaskStatus
        ? TaskCardTaskStatusText : StatusText;
    public bool GroupIsCompleted => Name == SubagentTool.ToolName && HasTaskCardTaskStatus
        ? TaskState == "completed" : IsCompleted;
    public bool GroupIsError => Name == SubagentTool.ToolName && HasTaskCardTaskStatus
        ? TaskState is "failed" or "interrupted" : IsError;

    /// <summary>
    /// The background task this call started, read from its result — set for a
    /// Python run sent to the background (or timed out into it) and for a sub-agent.
    /// The call itself completes at once; the card then follows the task.
    /// </summary>
    public string? SpawnedAgentId => Name == SubagentTool.ToolName ? _cardResultAgentId : null;
    public string? BackgroundTaskId { get; private set; }

    /// <summary>The task's state as the registry reports it; null when this session
    /// never saw the task (it ran before a restart).</summary>
    [ObservableProperty] private string? _taskState;

    public bool IsBackgroundRunning => BackgroundTaskId is not null && TaskState == "running";

    partial void OnTaskStateChanged(string? value)
    {
        OnPropertyChanged(nameof(IsBackgroundRunning));
        RefreshComputed();
        RefreshTaskCard();
    }

    private void ReadBackgroundTask(string? resultJson)
    {
        if (BackgroundTaskId is not null || string.IsNullOrWhiteSpace(resultJson)) return;
        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("background", out var flag) || flag.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("task_id", out var id) || id.ValueKind != JsonValueKind.String)
                return;
            BackgroundTaskId = id.GetString();
            // Just started; the registry corrects it from here.
            TaskState ??= "running";
            OnPropertyChanged(nameof(BackgroundTaskId));
            OnPropertyChanged(nameof(IsBackgroundRunning));
            RefreshComputed();
        }
        catch (JsonException) { }
    }

    private void ReadTaskCardResult(string? resultJson)
    {
        _resultFailed = false;
        ComputerStatus = null;
        _cardResultLabel = null;
        _cardResultModel = null;
        _cardResultAgentId = null;
        _cardResultOutput = null;
        _cardItems = [];
        _exitCode = null;
        _isPlainResult = false;
        if (string.IsNullOrWhiteSpace(resultJson)) return;
        if (ComputerUseOptions.TryStripPrefix(Name, out _) && resultJson.StartsWith("同批前序操作失败或效果未确认"))
        {
            ComputerStatus = "未执行";
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (Name == "read_file")
            {
                var partial = root.TryGetProperty("truncated", out var truncated) && truncated.ValueKind == JsonValueKind.True
                    || root.TryGetProperty("offset", out var offset) && offset.ValueKind == JsonValueKind.Number
                        && offset.TryGetInt32(out var firstLine) && firstLine > 1;
                if (_partialSkillRead != partial)
                {
                    _partialSkillRead = partial;
                    RefreshArgDerived();
                }
            }
            if (ComputerUseOptions.TryStripPrefix(Name, out _)) ComputerStatus = ComputerUseOutcome.Status(root);
            _resultFailed = root.TryGetProperty("success", out var success)
                            && success.ValueKind == JsonValueKind.False;
            _exitCode = root.TryGetProperty("exit_code", out var exit) && exit.TryGetInt64(out var code) ? code : null;
            _isPlainResult = root.TryGetProperty("plain", out var plain) && plain.ValueKind == JsonValueKind.True;
            _cardResultLabel = CardString(root, "label");
            _cardResultModel = CardString(root, "model");
            _cardResultAgentId = CardString(root, "agent_id");
            _cardResultOutput = CardString(root, "error")
                                ?? CardString(root, "content")
                                ?? CardString(root, "recent_output")
                                ?? CardString(root, "report")
                                ?? CardString(root, "answer");

            var collectionName = root.TryGetProperty("agents", out var agents)
                                 && agents.ValueKind == JsonValueKind.Array ? "agents" : "tasks";
            if (root.TryGetProperty(collectionName, out var items) && items.ValueKind == JsonValueKind.Array)
                _cardItems = items.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.Object)
                    .Select(item => new TaskCardItem(
                        CardString(item, "label") ?? CardString(item, "agent_id")
                            ?? CardString(item, "task_id") ?? "任务",
                        CardString(item, "status"),
                        CardString(item, "recent_output") ?? CardString(item, "report"),
                        Name == TaskTools.StatusToolName ? CardString(item, "task_id") : null))
                    .ToArray();
            else if (Name == TaskTools.StatusToolName && CardString(root, "status") is { } status)
            {
                _cardItems = [new TaskCardItem(
                    CardString(root, "label") ?? CardString(root, "task_id") ?? "任务",
                    status,
                    CardString(root, "recent_output") ?? CardString(root, "report"),
                    // Delegated tasks are not in the local registry, which would call them interrupted.
                    CardString(root, "task_id") is { } id && !id.StartsWith("dispatch-", StringComparison.Ordinal) ? id : null)];
                _cardResultOutput = null;
            }
            else if (Name == TaskTools.StopToolName && CardString(root, "status") is { } stopStatus)
                _cardItems = [new TaskCardItem(
                    CardString(root, "task_id") ?? "任务", stopStatus, null)];
        }
        catch (JsonException) { }
    }

    private static string? CardString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    internal static string CardStatus(string? status) => status switch
    {
        "running" => "运行中",
        "completed" => "已完成",
        "failed" => "失败",
        "cancelled" or "stopped" => "已停止",
        "interrupted" => "已中断",
        "waiting" => "等待用户",
        "queued" => "排队中",
        "unknown" => "状态未知",
        "stop_requested" => "停止中",
        "idle" => "空闲",
        _ => status ?? string.Empty
    };

    private void RefreshTaskCard()
    {
        OnPropertyChanged(nameof(TaskCardSubtitle));
        OnPropertyChanged(nameof(HasTaskCardSubtitle));
        OnPropertyChanged(nameof(TaskCardInput));
        OnPropertyChanged(nameof(HasTaskCardInput));
        OnPropertyChanged(nameof(TaskCardItems));
        OnPropertyChanged(nameof(HasTaskCardItems));
        OnPropertyChanged(nameof(TaskCardOutput));
        OnPropertyChanged(nameof(HasTaskCardOutput));
        OnPropertyChanged(nameof(AgentOutput));
        OnPropertyChanged(nameof(HasAgentOutput));
        OnPropertyChanged(nameof(ShowResultFold));
        OnPropertyChanged(nameof(TaskCardTaskStatus));
        OnPropertyChanged(nameof(HasTaskCardTaskStatus));
        OnPropertyChanged(nameof(TaskCardTaskStatusText));
        OnPropertyChanged(nameof(HeaderArgPreview));
        OnPropertyChanged(nameof(HasHeaderArgPreview));
        OnPropertyChanged(nameof(DisplayLabel));
        OnPropertyChanged(nameof(DisplayIconGlyph));
    }

    public void Apply(ToolCallDelta delta)
    {
        Origin = delta.Origin;
        // The reviewer's approval of a non-Python call arrives as an activity. It is
        // kept as a note on the card rather than as the running activity.
        if (delta.Activity is { } activity
            && activity.StartsWith(ToolActivity.AutoApprovedPrefix, StringComparison.Ordinal))
        {
            _approvalNote = "自动审批通过：" + activity[ToolActivity.AutoApprovedPrefix.Length..];
            OnPropertyChanged(nameof(ApprovalNote));
            OnPropertyChanged(nameof(HasApprovalNote));
            delta = delta with { Activity = null };
        }
        Status = delta.Status;
        if (IsInFlight) InFlightSince ??= System.Diagnostics.Stopwatch.GetTimestamp();
        if (delta.Activity is not null || Status != "running") _activity = delta.Activity;

        if (IsPlaceholderToolName(Name) && !IsPlaceholderToolName(delta.Name))
            Name = delta.Name;

        // Deltas are partial. A tool surfaces across multiple phases: the call
        // phase carries the name + arguments, while a later result/echo phase may
        // omit them (Claude Code's tool_result echo has no tool name and sends
        // "tool" as a placeholder, with no input). Never let a blank or
        // placeholder value clobber the good value an earlier phase established.
        if (!string.IsNullOrWhiteSpace(delta.Label))
            Label = delta.Label!;
        else if (!string.IsNullOrWhiteSpace(delta.Name) && !IsPlaceholderToolName(delta.Name))
            Label = ToolLabelFor(delta.Name);

        if (!string.IsNullOrWhiteSpace(delta.Summary)) Summary = delta.Summary;
        if (Name == UserQuestionDefaults.ToolName && Status is "cancelled" or "interrupted")
            Detail = UserQuestionHistory.Detail(string.Empty, Status, null);
        else if (!string.IsNullOrWhiteSpace(delta.Detail)) Detail = delta.Detail;

        var incomingArgs = string.IsNullOrWhiteSpace(delta.ArgumentsJson) && IsSearch
            ? BuildSearchArgumentsFromSummary(delta.Summary)
            : delta.ArgumentsJson;
        if (!string.IsNullOrWhiteSpace(incomingArgs))
            ArgumentsJson = incomingArgs;

        if (!string.IsNullOrWhiteSpace(delta.ResultPreviewJson))
            ResultPreviewJson = delta.ResultPreviewJson;

        if (!string.IsNullOrWhiteSpace(delta.BackgroundTaskId)
            && BackgroundTaskId != delta.BackgroundTaskId)
        {
            BackgroundTaskId = delta.BackgroundTaskId;
            TaskState ??= "running";
            OnPropertyChanged(nameof(BackgroundTaskId));
        }
        if (!string.IsNullOrWhiteSpace(delta.TaskState)) TaskState = delta.TaskState;

        if (!string.IsNullOrWhiteSpace(delta.Provider)) Provider = delta.Provider;
        RefreshComputed();
    }

    /// <summary>Placeholder tool names carried by phases that don't actually know
    /// the tool (Claude Code's tool_result echo sends "tool"). We must not let
    /// these overwrite the real label captured from the call phase.</summary>
    private static bool IsPlaceholderToolName(string? name) =>
        string.IsNullOrWhiteSpace(name)
        || string.Equals(name, "tool", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "unknown", StringComparison.OrdinalIgnoreCase);

    partial void OnStatusChanged(string value)
    {
        RefreshQuestionReview();
        RefreshComputed();
    }
    partial void OnNameChanged(string value)
    {
        OnPropertyChanged(nameof(IconGlyph));
        OnPropertyChanged(nameof(IsSearch));
        OnPropertyChanged(nameof(IsMemoryTool));
        OnPropertyChanged(nameof(IsGenericTool));
        OnPropertyChanged(nameof(IsKnownBuiltInTool));
        OnPropertyChanged(nameof(IsUserQuestion));
        RefreshQuestionReview();
        OnPropertyChanged(nameof(ShowArgumentsFold));
        OnPropertyChanged(nameof(IsFileOperation));
        OnPropertyChanged(nameof(IsTaskCard));
        ArgsView = ToolArgsExtractor.Extract(value, ArgumentsJson);
        RefreshArgDerived();
    }
    partial void OnLabelChanged(string value) => OnPropertyChanged(nameof(DisplayLabel));
    partial void OnSummaryChanged(string? value) => OnPropertyChanged(nameof(HasSummary));
    partial void OnDetailChanged(string? value)
    {
        OnPropertyChanged(nameof(HasDetail));
        if (Name == AgentTools.Todo) OnPropertyChanged(nameof(HeaderArgPreview));
    }
    partial void OnArgumentsJsonChanged(string? value)
    {
        OnPropertyChanged(nameof(HasArguments));
        OnPropertyChanged(nameof(DisplayArgumentsJson));
        ArgsView = ToolArgsExtractor.Extract(Name, value);
        if (Name == AgentTools.Edit)
        {
            FileChanges = AgentFileChange.FromArguments(value).Select(c => new AgentFileChangeViewModel(c, null)).ToArray();
            OnPropertyChanged(nameof(FileChanges));
            OnPropertyChanged(nameof(HasFileChanges));
        }
        RefreshQuestionReview();
        RefreshArgDerived();
        RefreshTaskCard();
    }

    /// <summary>Everything downstream of <see cref="ArgsView"/>. Skill-ness is one
    /// of them: arguments arrive after the name, so a card that only refreshed on
    /// the name would stay labelled 读取文件 for the whole turn.</summary>
    private void RefreshArgDerived()
    {
        OnPropertyChanged(nameof(IsTaskLogRead));
        OnPropertyChanged(nameof(IsTaskCard));
        OnPropertyChanged(nameof(GroupKey));
        OnPropertyChanged(nameof(SkillName));
        OnPropertyChanged(nameof(IsSkillLoad));
        OnPropertyChanged(nameof(DisplayLabel));
        OnPropertyChanged(nameof(DisplayIconGlyph));
        OnPropertyChanged(nameof(HeaderArgPreview));
        OnPropertyChanged(nameof(HasHeaderArgPreview));
    }
    partial void OnResultPreviewJsonChanged(string? value)
    {
        OnPropertyChanged(nameof(HasResultPreview));
        OnPropertyChanged(nameof(DisplayResultPreviewJson));
        ReadTaskCardResult(value);
        RefreshQuestionReview();
        ReadBackgroundTask(value);
        RefreshComputed();
        RefreshTaskCard();
    }
    partial void OnProviderChanged(string? value) => OnPropertyChanged(nameof(HasProvider));

    private void RefreshComputed()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsInFlight));
        OnPropertyChanged(nameof(GroupStatusText));
        OnPropertyChanged(nameof(GroupIsCompleted));
        OnPropertyChanged(nameof(GroupIsError));
    }

    private static string ToolLabelFor(string name) => LabelFor(name);
    public static string LabelFor(string name) => name switch
    {
        SkillLoadKey => "加载技能",
        "search_web" or "web_search" => "联网搜索",
        "web_fetch" or "steel_browser" => "网页阅读",
        "browser" => "浏览器",
        ComputerUseKey => "计算机使用",
        _ when ComputerUseOptions.TryStripPrefix(name, out var action) => ComputerUseGuard.DisplayNameFor(action, null),
        "execute_python_code" => "Python",
        "read_file" => "读取文件",
        "glob_files" => "查找文件",
        "grep_files" => "搜索内容",
        "view_image" => "查看图片",
        "analyze_image" => "图片分析",
        "generate_image" => "生成图片",
        UserQuestionDefaults.ToolName => "向你提问",
        MemoryTools.RecallToolName => "检索记忆",
        MemoryTools.WriteToolName => "更新记忆",
        "delegate_task" => "委派任务",
        "list_agents" => "查看可用引擎",
        "list_conversations" => "查找工作对话",
        "read_conversation" => "读取工作对话",
        "send_message" => "发送消息",
        SubagentTool.ToolName => "派发子代理",
        "send_agent_message" => "发送消息",
        "followup_agent" => "追加任务",
        "wait_agents" => "等待子代理",
        TaskTools.StatusToolName => "查看任务",
        TaskTools.StopToolName => "停止任务",
        AgentTools.Command => "运行命令",
        AgentTools.Edit => "修改文件",
        AgentTools.Task => "子代理",
        AgentTools.Todo => "任务列表",
        AgentTools.Mode => "审批模式",
        AgentTools.Other => "使用工具",
        // Claude Code / Codex agent tools (PascalCase). Friendly labels so the
        // console cards read naturally instead of bare English tool names.
        "Read" => "读取文件",
        "Write" => "写入文件",
        "Edit" or "MultiEdit" => "编辑文件",
        "Bash" or "BashOutput" => "命令执行",
        "Glob" => "查找文件",
        "Grep" => "搜索内容",
        "Task" => "子任务",
        "WebFetch" => "网页阅读",
        "WebSearch" => "联网搜索",
        "TodoWrite" => "任务清单",
        "NotebookEdit" => "编辑笔记本",
        "apply_patch" => "应用补丁",
        _ => string.IsNullOrWhiteSpace(name) ? "工具调用" : name
    };

    private static string? BuildSearchArgumentsFromSummary(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return null;
        var queries = summary
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(query => !string.IsNullOrWhiteSpace(query))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(query => new Dictionary<string, string> { ["query"] = query })
            .ToArray();
        return queries.Length == 0 ? null : JsonSerializer.Serialize(new Dictionary<string, object> { ["queries"] = queries });
    }

    private static string? FormatDisplayJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return json;

        if (!StreamingJson.CouldBeComplete(json))
            return DecodeUnicodeEscapes(json);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var displayRoot = DecodeJsonStringValues(doc.RootElement);
            return JsonSerializer.Serialize(displayRoot, DisplayJsonOptions);
        }
        catch (JsonException)
        {
            return DecodeUnicodeEscapes(json);
        }
    }

    private static JsonNode? DecodeJsonStringValues(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var obj = new JsonObject();
                foreach (var property in element.EnumerateObject())
                    obj[property.Name] = DecodeJsonStringValues(property.Value);
                return obj;

            case JsonValueKind.Array:
                var array = new JsonArray();
                foreach (var item in element.EnumerateArray())
                    array.Add(DecodeJsonStringValues(item));
                return array;

            case JsonValueKind.String:
                return JsonValue.Create(DecodeUnicodeEscapes(element.GetString() ?? string.Empty));

            case JsonValueKind.Number:
                return JsonNode.Parse(element.GetRawText());

            case JsonValueKind.True:
                return JsonValue.Create(true);

            case JsonValueKind.False:
                return JsonValue.Create(false);

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            default:
                return null;
        }
    }

    private static string DecodeUnicodeEscapes(string text)
    {
        if (string.IsNullOrEmpty(text)
            || (!text.Contains(@"\u", StringComparison.Ordinal)
                && !text.Contains(@"\U", StringComparison.Ordinal)))
        {
            return text;
        }

        return UnicodeEscapeRegex().Replace(text, match =>
        {
            var isLong = match.Groups["long"].Success;
            var hex = isLong ? match.Groups["long"].Value : match.Groups["short"].Value;
            try
            {
                var value = Convert.ToInt32(hex, 16);
                return isLong ? char.ConvertFromUtf32(value) : ((char)value).ToString();
            }
            catch (ArgumentException)
            {
                return match.Value;
            }
            catch (OverflowException)
            {
                return match.Value;
            }
            catch (FormatException)
            {
                return match.Value;
            }
        });
    }

    [GeneratedRegex(@"\\(?:u(?<short>[0-9a-fA-F]{4})|U(?<long>[0-9a-fA-F]{8}))", RegexOptions.CultureInvariant)]
    private static partial Regex UnicodeEscapeRegex();
}

/// <summary>
/// "This turn was about that artifact" — shown on the user bubble in place of
/// the source the model received, and persisted with the message.
/// </summary>
public sealed record ArtifactRefChip(string Title, string Badge, int Version, int VersionCount)
{
    public string Label => VersionCount > 1 ? $"{Title} · v{Version}" : Title;
}
