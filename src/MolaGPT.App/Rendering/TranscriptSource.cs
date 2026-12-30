using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Threading;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Desktop.Services;
using MolaGPT.Presentation;
using MolaGPT.Presentation.Artifacts;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Rendering;

/// <summary>
/// Flattens <see cref="ChatViewModel.Messages"/> into the row list the
/// transcript actually virtualizes, and keeps it in sync incrementally.
///
/// Three properties this has to hold, in order of how badly they hurt when lost:
///
///  1. A delta must not rebuild the world. Each message owns a contiguous run of
///     rows; a change re-flattens that message only, and the splice below keeps
///     the unchanged prefix, so a streaming answer touches one or two rows per
///     tick instead of the whole transcript.
///  2. Keys must be stable. A row whose key is unchanged keeps its realized
///     container, which is what stops the viewport flickering while text streams
///     in underneath the user's cursor.
///  3. Rebuilds must coalesce. Deltas arrive faster than frames; without the
///     dirty set below, a fast stream schedules more re-flattens than the UI
///     thread can retire and the window stops responding — which is exactly the
///     failure mode this migration exists to remove.
/// </summary>
public sealed class TranscriptSource : ObservableCollection<TranscriptRow>, IDisposable
{
    private sealed class Segment
    {
        public ActionRow? Actions;
        public bool TailOnly;
        public int ProseStart = -1;
        public int DisplayRevision = -1;
        public Dictionary<string, MolaGptMarkupSplitter.MarkupUnit>? WebCalls;
        public int Start;
        public List<TranscriptRow> Rows = new();
        /// <summary>Last parse per text block index, so streaming can re-parse
        /// only the tail rather than the whole body.</summary>
        public readonly Dictionary<int, RenderDocument> Documents = new();
        public readonly Dictionary<string, ToolCallViewModel> WebTools = new();
    }

    private static readonly Regex s_htmlComment = new(@"<!--[\s\S]*?-->", RegexOptions.Compiled);

    private readonly ChatViewModel _chat;
    private readonly Dictionary<MessageViewModel, Segment> _segments = new();
    private readonly List<MessageViewModel> _order = new();
    private readonly HashSet<MessageViewModel> _dirty = new();
    private readonly Dictionary<MessageViewModel, Dictionary<string, ToolRunRow>> _toolRuns = new();
    private readonly Dictionary<MessageViewModel, Dictionary<string, ProcessTimelineRow>> _processTimelines = new();
    private readonly Func<bool> _canAutoCollapse;
    private readonly DispatcherTimer _toolFoldTimer;
    private readonly HashSet<ToolRunRow> _changedToolRuns = new();
    private readonly HashSet<ProcessTimelineRow> _changedTimelines = new();
    private bool _building;

    // Fences the user switched between chip and code, by message and ordinal.
    // Outside the rows because a message's rows are all rebuilt when it is
    // saved (its key changes from the instance hash to the id).
    private readonly Dictionary<MessageViewModel, Dictionary<int, bool>> _fenceChoices = new();
    private bool _flushQueued;
    private bool _disposed;

    public TranscriptSource(ChatViewModel chat, Func<bool>? canAutoCollapse = null)
    {
        _chat = chat;
        _canAutoCollapse = canAutoCollapse ?? (() => true);
        _toolFoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _toolFoldTimer.Tick += OnToolFoldTick;
        _chat.Messages.CollectionChanged += OnMessagesChanged;
        _chat.PropertyChanged += OnChatPropertyChanged;
        Reset();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _toolFoldTimer.Stop();
        _toolFoldTimer.Tick -= OnToolFoldTick;
        foreach (var message in _toolRuns.Keys.ToArray()) RemoveToolRuns(message);
        foreach (var message in _processTimelines.Keys.ToArray()) RemoveProcessTimelines(message);
        _chat.Messages.CollectionChanged -= OnMessagesChanged;
        _chat.PropertyChanged -= OnChatPropertyChanged;
        foreach (var message in _order) Unsubscribe(message);
        _order.Clear();
        _segments.Clear();
        Clear();
    }

    // ---- collection wiring -------------------------------------------------

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Loading a conversation replaces the whole list; anything finer-grained
        // is an append during streaming or a removal on retry.
        if (e.Action is NotifyCollectionChangedAction.Reset
            || e.OldItems is { Count: > 0 } && e.NewItems is { Count: > 0 })
        {
            Reset();
            return;
        }

        if (e.OldItems is { Count: > 0 })
        {
            foreach (MessageViewModel message in e.OldItems) RemoveMessage(message);
        }

        if (e.NewItems is { Count: > 1 } batch && e.NewStartingIndex == 0)
        {
            // Prepending history must preserve existing containers and the
            // scroll anchor. Shift their positions only once for the page.
            CheckReentrancy();
            var rows = new List<TranscriptRow>();
            var messages = batch.Cast<MessageViewModel>().ToArray();
            _order.InsertRange(0, messages);
            foreach (var message in messages)
            {
                var segment = new Segment { Start = rows.Count };
                _segments.Add(message, segment);
                Subscribe(message);
                segment.Rows = Build(message, segment);
                rows.AddRange(segment.Rows);
            }
            ShiftFrom(messages.Length, rows.Count);
            ((List<TranscriptRow>)Items).InsertRange(0, rows);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, rows, 0));
        }
        else if (e.NewItems is { Count: > 0 })
        {
            var index = e.NewStartingIndex;
            foreach (MessageViewModel message in e.NewItems)
                InsertMessage(message, index++);
        }
    }

    /// <summary>
    /// Rebuild every row for a wholesale change — opening a conversation, or a
    /// retry that replaces the tail.
    ///
    /// The rows are built into <see cref="Collection{T}.Items"/> and published
    /// with a single Reset. Going through <see cref="InsertMessage"/> per
    /// message (and therefore <c>Insert</c> per row) raised one
    /// CollectionChanged for every row in the transcript — around 300 for an
    /// ordinary conversation — and the list re-ran container bookkeeping and
    /// invalidated layout on each one. Incremental paths (<see cref="InsertMessage"/>,
    /// <see cref="Splice"/>) are untouched: their whole point is to move as few
    /// rows as possible while text is streaming in.
    /// </summary>
    private void Reset()
    {
        foreach (var message in _order) Unsubscribe(message);
        _order.Clear();
        _segments.Clear();
        _dirty.Clear();
        _chat.ArtifactWorkspace.ClearFences();
        // A retry resets too, and the turns before it keep their choices.
        foreach (var gone in _fenceChoices.Keys.Where(m => !_chat.Messages.Contains(m)).ToList())
            _fenceChoices.Remove(gone);
        foreach (var gone in _toolRuns.Keys.Where(m => !_chat.Messages.Contains(m)).ToArray())
            RemoveToolRuns(gone);
        foreach (var gone in _processTimelines.Keys.Where(m => !_chat.Messages.Contains(m)).ToArray())
            RemoveProcessTimelines(gone);

        CheckReentrancy();
        Items.Clear();

        foreach (var message in _chat.Messages)
        {
            var segment = new Segment { Start = Items.Count };
            _order.Add(message);
            _segments[message] = segment;
            Subscribe(message);

            segment.Rows = Build(message, segment);
            foreach (var row in segment.Rows) Items.Add(row);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    private void InsertMessage(MessageViewModel message, int index)
    {
        if (_segments.ContainsKey(message)) return;

        index = Math.Clamp(index, 0, _order.Count);
        var segment = new Segment { Start = index == 0 ? 0 : SegmentEnd(_order[index - 1]) };

        _order.Insert(index, message);
        _segments[message] = segment;
        Subscribe(message);

        var rows = Build(message, segment);
        for (var i = 0; i < rows.Count; i++)
            Insert(segment.Start + i, rows[i]);
        segment.Rows = rows;
        ShiftFrom(index + 1, rows.Count);
    }

    private void RemoveMessage(MessageViewModel message)
    {
        if (!_segments.TryGetValue(message, out var segment)) return;

        var index = _order.IndexOf(message);
        for (var i = segment.Rows.Count - 1; i >= 0; i--)
            RemoveAt(segment.Start + i);

        _order.RemoveAt(index);
        _segments.Remove(message);
        _dirty.Remove(message);
        _fenceChoices.Remove(message);
        RemoveToolRuns(message);
        RemoveProcessTimelines(message);
        Unsubscribe(message);
        _chat.ArtifactWorkspace.RemoveMessage(message);
        ShiftFrom(index, -segment.Rows.Count);
    }

    private int SegmentEnd(MessageViewModel message) =>
        _segments.TryGetValue(message, out var s) ? s.Start + s.Rows.Count : 0;

    /// <summary>Index of the first row <paramref name="message"/> owns, or -1.</summary>
    public int FirstRowOf(MessageViewModel message) =>
        _segments.TryGetValue(message, out var s) && s.Rows.Count > 0 ? s.Start : -1;

    private void ShiftFrom(int orderIndex, int delta)
    {
        if (delta == 0) return;
        for (var i = orderIndex; i < _order.Count; i++)
            _segments[_order[i]].Start += delta;
    }

    // ---- change subscriptions ---------------------------------------------

    private void Subscribe(MessageViewModel message)
    {
        message.PropertyChanged += OnMessagePropertyChanged;
        message.DisplayBlocks.CollectionChanged += OnDisplayBlocksChanged;
        message.ToolCalls.CollectionChanged += OnToolCallsChanged;
    }

    private void Unsubscribe(MessageViewModel message)
    {
        message.PropertyChanged -= OnMessagePropertyChanged;
        message.DisplayBlocks.CollectionChanged -= OnDisplayBlocksChanged;
        message.ToolCalls.CollectionChanged -= OnToolCallsChanged;
    }

    private static readonly string[] RebuildTriggers =
    {
        nameof(MessageViewModel.Content),
        nameof(MessageViewModel.InlineAgents),
        nameof(MessageViewModel.IsStreaming),
        // Not for the rows it produces — it produces none — but because the
        // trailing fade is decided during the splice, and it has to be taken
        // off again when the last of the text has been revealed.
        nameof(MessageViewModel.IsRevealing),
        nameof(MessageViewModel.IsPending),
        nameof(MessageViewModel.IsLatestAssistant),
        nameof(MessageViewModel.ModelLabel),
        nameof(MessageViewModel.PersonaName),
        nameof(MessageViewModel.WasStopped),
        nameof(MessageViewModel.FinishReason)
    };

    private void OnMessagePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MessageViewModel message) return;
        if (e.PropertyName == nameof(MessageViewModel.ThinkingSegments))
        {
            MarkDirty(message);
            return;
        }
        if (e.PropertyName is not { } name || Array.IndexOf(RebuildTriggers, name) < 0) return;
        MarkDirty(message, name == nameof(MessageViewModel.Content));
    }

    private void OnDisplayBlocksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // ObservableCollection does not name its owner, so find the message whose
        // block list this is. The transcript is short enough that a scan is
        // cheaper than keeping a second dictionary in sync.
        foreach (var message in _order)
        {
            if (ReferenceEquals(message.DisplayBlocks, sender))
            {
                MarkDirty(message);
                return;
            }
        }
    }

    private void OnToolCallsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var message in _order)
        {
            if (!ReferenceEquals(message.ToolCalls, sender)) continue;
            MarkDirty(message);
            break;
        }
    }

    private void RemoveToolRuns(MessageViewModel message)
    {
        if (!_toolRuns.Remove(message, out var runs)) return;
        foreach (var run in runs.Values)
        {
            run.Changed -= OnToolRunChanged;
            _changedToolRuns.Remove(run);
            run.Dispose();
        }
    }

    private void RemoveProcessTimelines(MessageViewModel message)
    {
        if (!_processTimelines.Remove(message, out var timelines)) return;
        foreach (var timeline in timelines.Values)
        {
            timeline.Changed -= OnProcessTimelineChanged;
            _changedTimelines.Remove(timeline);
            timeline.Dispose();
        }
    }

    private void OnToolRunChanged(object? sender, EventArgs e)
    {
        if (sender is not ToolRunRow run || _building) return;
        _changedToolRuns.Add(run);
        MarkDirty(run.Message);
    }

    private void OnProcessTimelineChanged(object? sender, EventArgs e)
    {
        if (sender is not ProcessTimelineRow timeline || _building) return;
        _changedTimelines.Add(timeline);
        MarkDirty(timeline.Message);
    }

    private void OnToolFoldTick(object? sender, EventArgs e)
    {
        var pendingRuns = _toolRuns.Values.SelectMany(runs => runs.Values)
            .Where(run => run.NeedsAutoCollapse).ToArray();
        var pendingTimelines = _processTimelines.Values.SelectMany(timelines => timelines.Values)
            .Where(timeline => timeline.NeedsAutoCollapse).ToArray();
        if (pendingRuns.Length == 0 && pendingTimelines.Length == 0)
        {
            _toolFoldTimer.Stop();
            return;
        }
        var allowed = _canAutoCollapse();
        foreach (var run in pendingRuns) run.TryAutoCollapse(allowed);
        foreach (var timeline in pendingTimelines) timeline.TryAutoCollapse(allowed);
    }

    private static bool IsVisuallyEmptyBlock(RenderBlock block)
    {
        if (block is not ParagraphBlock paragraph) return false;
        var text = paragraph.Markdown;
        if (string.IsNullOrEmpty(text)) return true;
        if (text.Contains("<!--", StringComparison.Ordinal))
            text = s_htmlComment.Replace(text, string.Empty);
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch) && ch != '\u200B' && ch != '\uFEFF')
                return false;
        }
        return true;
    }

    internal static int CountProseCharacters(IEnumerable<RenderBlock> blocks)
    {
        var count = 0;
        foreach (var block in blocks)
        {
            var markdown = block switch
            {
                ParagraphBlock paragraph => paragraph.Markdown,
                HeadingBlock heading => heading.Markdown,
                QuoteBlock quote => quote.Markdown,
                ListBlock list => list.Markdown,
                _ => null
            };
            // Oversized payload-like paragraphs wait for turn completion rather than a second full parse.
            if (markdown is null || markdown.Length > 8192) continue;
            foreach (var character in Markdig.Markdown.ToPlainText(markdown))
            {
                if (!char.IsWhiteSpace(character)) count++;
                if (count >= 240) return count;
            }
        }
        return count;
    }

    // ---- chip or code --------------------------------------------------------

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ChatViewModel.CodeFenceKinds)) return;
        // In place: a settings change should not scroll or rebuild anything
        // but the fences it is about. A fence switched by hand stays switched.
        foreach (var row in this)
        {
            if (row is ArtifactFenceRow fence)
                fence.Apply(ResolveShowCode(fence.Message, fence.Ordinal, fence.Kind));
        }
    }

    private bool ResolveShowCode(MessageViewModel message, int ordinal, ArtifactRenderKind kind) =>
        _fenceChoices.TryGetValue(message, out var choices) && choices.TryGetValue(ordinal, out var chosen)
            ? chosen
            : _chat.CodeFenceKinds.Contains(kind);

    private void RememberFenceChoice(ArtifactFenceRow row, bool showCode)
    {
        // Switching back to what settings say is not a choice to keep: that
        // fence should go on following the setting.
        if (showCode == _chat.CodeFenceKinds.Contains(row.Kind))
        {
            if (_fenceChoices.TryGetValue(row.Message, out var existing)) existing.Remove(row.Ordinal);
            return;
        }

        if (!_fenceChoices.TryGetValue(row.Message, out var choices))
            _fenceChoices[row.Message] = choices = new Dictionary<int, bool>();
        choices[row.Ordinal] = showCode;
    }

    private void MarkDirty(MessageViewModel message, bool tailOnly = false)
    {
        if (_disposed || !_segments.TryGetValue(message, out var segment)) return;
        segment.TailOnly = _dirty.Add(message) ? tailOnly : segment.TailOnly && tailOnly;
        if (_flushQueued) return;

        _flushQueued = true;
        Dispatcher.UIThread.Post(Flush, DispatcherPriority.Render);
    }

    private void Flush()
    {
        _flushQueued = false;
        if (_disposed || _dirty.Count == 0) return;

        // Snapshot: rebuilding raises collection events, and a handler could in
        // principle mark something else dirty.
        var pending = _dirty.ToArray();
        _dirty.Clear();

        foreach (var message in pending)
        {
            if (_segments.TryGetValue(message, out var segment))
                Splice(message, segment);
        }
    }

    // ---- flatten + splice --------------------------------------------------

    private List<TranscriptRow> Build(MessageViewModel message, Segment segment)
    {
        // A user turn is one row: bubble plus the avatar beside it, exactly as
        // MessageItemView lays it out. Splitting it would put the avatar on its
        // own line.
        if (string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
        {
            // Written by the app, not typed by the user: a line, not a bubble.
            if (message.IsTaskNotification)
                return new List<TranscriptRow> { new TaskNoticeRow(message) };

            segment.Documents.TryGetValue(0, out var userPrevious);
            var userDocument = MessageDocumentParser.ParseIncremental(userPrevious, message.VisibleContent);
            segment.Documents[0] = userDocument;
            return new List<TranscriptRow> { new UserMessageRow(message, userDocument.Blocks) };
        }

        var rows = new List<TranscriptRow> { new HeaderRow(message) };

        if (message.IsPending)
            rows.Add(new PendingRow(message));

        // Canvas fences are found here, where the answer is already being
        // parsed for display, and handed to the workspace — so the chip, the
        // list and the canvas are always looking at the same fences.
        var messageDone = !message.IsStreaming && !message.IsRevealing;
        var fences = new List<FenceSnapshot>();
        if (!_toolRuns.TryGetValue(message, out var cachedRuns))
            _toolRuns[message] = cachedRuns = new Dictionary<string, ToolRunRow>();
        if (!_processTimelines.TryGetValue(message, out var cachedTimelines))
            _processTimelines[message] = cachedTimelines = new Dictionary<string, ProcessTimelineRow>(StringComparer.Ordinal);
        var seenRuns = new HashSet<string>();
        var seenTimelines = new HashSet<string>(StringComparer.Ordinal);
        var followingProse = new Dictionary<ToolRunRow, int>();
        var pendingTools = new List<IReadOnlyList<ToolCallViewModel>>();
        var pendingProcess = new List<ProcessRunInput>();
        var pendingSlides = new List<SlidesCardRow>();
        var messageSlides = new Dictionary<string, SlidesCardRow>(StringComparer.Ordinal);
        var markupTools = new Dictionary<string, MarkupUnitBlock>();
        var thinkingTools = message.ToolCalls.Count > 0 ? WebToolPresentation.ThinkingTools(message) : null;
        var seenWebCalls = new HashSet<string>(StringComparer.Ordinal);
        if (segment.DisplayRevision != message.DisplayRevision)
        {
            segment.DisplayRevision = message.DisplayRevision;
            segment.WebCalls = message.DisplayBlocks.Count > 1 && message.Content.Contains("data-tool-call=", StringComparison.OrdinalIgnoreCase)
                ? MolaGptMarkupSplitter.Split(message.Content).Where(unit => unit.ToolCallId is not null)
                    .ToDictionary(unit => unit.ToolCallId!, StringComparer.Ordinal)
                : null;
        }
        var completeWebCalls = segment.WebCalls;
        var slidesService = Application.Current?.Resources["SlidesEditorService"] as SlidesEditorService;
        ToolRunRow? precedingRun = null;

        void RecordSlides(MolaGptMarkupSplitter.MarkupUnit unit)
        {
            if (unit.ToolVariant is not (MolaGptMarkupSplitter.Variant.Completed or MolaGptMarkupSplitter.Variant.Success)
                || unit.ToolName is not ("slides_create" or "slides_edit" or "slides_import")
                || !SlidesEditorService.IsPresentationId(unit.SlidesId))
                return;

            var slidesId = unit.SlidesId!;
            var (title, slideCount) = SlidesEditorService.ParseToolMetadata(unit.Metadata);
            var revision = unit.SlidesRevision;
            if (slidesService is not null)
            {
                if (slidesService.TryGetSummary(slidesId, out var cached)
                    && (revision is null || cached.Revision is null || cached.Revision >= revision))
                {
                    title = cached.Title ?? title;
                    slideCount = cached.SlideCount ?? slideCount;
                    revision = cached.Revision ?? revision;
                }
                if ((message.IsStreaming || message.IsRevealing) && unit.SlidesRevision is > 0 and var liveRev)
                    slidesService.NotifyAiUpdated(slidesId, liveRev);
            }

            if (messageSlides.TryGetValue(slidesId, out var existing))
            {
                existing.Update(title, slideCount, revision);
                rows.Remove(existing);
                pendingSlides.Remove(existing);
                pendingSlides.Add(existing);
                return;
            }

            var card = new SlidesCardRow(message, slidesId, title, slideCount, revision);
            messageSlides[slidesId] = card;
            pendingSlides.Add(card);
        }

        var placed = new HashSet<string>();
        void AddAgents(string key, SubagentViewModel[] agents)
        {
            FlushProcess(hasFollowingBody: true);
            precedingRun = null;
            if (rows[^1] is SubagentRow previous && previous.Agents[0].ConversationId is null && agents[0].ConversationId is null)
            {
                agents = previous.Agents.Concat(agents).Distinct().ToArray();
                rows.RemoveAt(rows.Count - 1);
            }
            rows.Add(new SubagentRow(message, key, agents));
        }

        void AddPendingTools(IReadOnlyList<ToolCallViewModel> tools)
        {
            if (tools.Count == 0) return;
            if (message.InlineAgents.Count == 0 || !tools.Any(t => message.InlineAgents.Any(a => a.ToolId == t.Id)))
            {
                QueueTools(tools);
                return;
            }
            foreach (var tool in tools)
            {
                var agent = message.InlineAgents.FirstOrDefault(a => a.ToolId == tool.Id).Agent;
                if (agent is null) QueueTools([tool]);
                else if (agent.ConversationId is not null)
                {
                    if (placed.Add(agent.Id))
                    {
                        var group = message.InlineAgents.Select(a => a.Agent).Where(a => a.ConversationId is not null).Distinct().ToArray();
                        foreach (var item in group) placed.Add(item.Id);
                        AddAgents(tool.Id, group);
                    }
                }
                else if (placed.Add(agent.Id)) AddAgents(tool.Id, [agent]);
            }
        }

        void QueueTools(IReadOnlyList<ToolCallViewModel> tools)
        {
            // Questions and prerequisite skills must stay visible when adjacent thinking/tools fold.
            if (tools.Any(t => t.IsUserQuestion || t.SkillName is SkillsViewModel.BrowserSkillName or SkillsViewModel.ComputerUseSkillName))
            {
                FlushProcess(hasFollowingBody: true);
                foreach (var standalone in tools)
                {
                    pendingTools.Add([standalone]);
                    FlushTools();
                }
                return;
            }
            var key = tools[0].GroupKey;
            if (key is not null
                && pendingProcess.LastOrDefault() is ProcessToolInput { Tools.Count: > 0 } previous
                && previous.Tools[0].GroupKey == key)
            {
                pendingProcess[^1] = new ProcessToolInput(previous.Tools.Concat(tools).ToArray());
            }
            else
            {
                pendingProcess.Add(new ProcessToolInput(tools));
            }
        }

        void FlushTools()
        {
            while (pendingTools.Count > 0)
            {
                var firstId = pendingTools[0][0].Id;
                var initial = !cachedRuns.TryGetValue(firstId, out var run);
                if (initial)
                {
                    run = new ToolRunRow(message, firstId);
                    run.Changed += OnToolRunChanged;
                    cachedRuns[firstId] = run;
                }
                var owned = new List<IReadOnlyList<ToolCallViewModel>>();
                var later = new List<IReadOnlyList<ToolCallViewModel>>();
                var pastBoundary = false;
                foreach (var group in pendingTools)
                {
                    var split = pastBoundary ? 0 : run!.RetiredToolIds is { } retired
                        ? group.TakeWhile(tool => retired.Contains(tool.Id)).Count() : group.Count;
                    if (split > 0) owned.Add(split == group.Count ? group : group.Take(split).ToArray());
                    if (split == group.Count) continue;
                    pastBoundary = true;
                    later.Add(group.Skip(split).ToArray());
                }
                _building = true;
                try
                {
                    run!.Sync(owned, animateNewEntries: !messageDone, markupTools);
                    run.UpdateContext(messageDone, 0);
                    if (initial && messageDone) run.TryAutoCollapse(allowed: true, initial: true);
                }
                finally { _building = false; }
                seenRuns.Add(firstId);
                rows.Add(run!);
                followingProse[run!] = 0;
                precedingRun = run;
                pendingTools.Clear();
                pendingTools.AddRange(later);
            }
        }

        void AddTimeline(string key, bool hasFollowingBody)
        {
            var initial = !cachedTimelines.TryGetValue(key, out var timeline);
            if (initial)
            {
                timeline = new ProcessTimelineRow(message, key);
                timeline.Changed += OnProcessTimelineChanged;
                cachedTimelines[key] = timeline;
            }
            _building = true;
            try
            {
                timeline!.Sync(
                    pendingProcess,
                    animateNewEntries: !messageDone,
                    markupTools,
                    hasFollowingBody,
                    settled: messageDone,
                    initial);
            }
            finally { _building = false; }
            seenTimelines.Add(key);
            rows.Add(timeline!);
        }

        void FlushProcess(bool hasFollowingBody)
        {
            if (pendingProcess.Count > 0)
            {
                if (pendingProcess.Any(step => step is ProcessThinkingInput))
                {
                    var firstKey = pendingProcess[0] switch
                    {
                        ProcessThinkingInput thinking => $"t:{thinking.Segment.TimelineIndex}",
                        ProcessToolInput tools when tools.Tools.Count > 0 => $"g:{tools.Tools[0].Id}",
                        _ => $"i:{rows.Count}"
                    };
                    AddTimeline(firstKey, hasFollowingBody);
                    precedingRun = null;
                    pendingProcess.Clear();
                }
                else
                {
                    foreach (var step in pendingProcess)
                    {
                        if (step is ProcessToolInput tools)
                            WebToolPresentation.Add(pendingTools, tools.Tools);
                    }
                    pendingProcess.Clear();
                    FlushTools();
                }
            }

            if (pendingSlides.Count > 0)
            {
                rows.AddRange(pendingSlides);
                pendingSlides.Clear();
            }
        }

        for (var i = 0; i < message.DisplayBlocks.Count; i++)
        {
            var block = message.DisplayBlocks[i];
            if (block.Tool is { } tool)
            {
                if (thinkingTools?.TryGetValue(tool.Id, out var thinkingMarkup) == true)
                {
                    markupTools[tool.Id] = thinkingMarkup.Markup;
                    RecordSlides(thinkingMarkup.Markup.Unit);
                }
                AddPendingTools([tool]);
                continue;
            }
            if (block.ToolGroup is { } group && group.Items.Count > 0)
            {
                foreach (var item in group.Items)
                {
                    if (thinkingTools?.TryGetValue(item.Id, out var thinkingMarkup) == true)
                    {
                        markupTools[item.Id] = thinkingMarkup.Markup;
                        RecordSlides(thinkingMarkup.Markup.Unit);
                    }
                }
                AddPendingTools(group.Items.ToArray());
                continue;
            }
            if (block.IsText)
            {
                segment.Documents.TryGetValue(i, out var previous);
                var document = MessageDocumentParser.ParseIncremental(previous, block.Text);
                segment.Documents[i] = document;
                for (var b = 0; b < document.Blocks.Count; b++)
                {
                    var renderBlock = document.Blocks[b];
                    IReadOnlyList<IReadOnlyList<ToolCallViewModel>> lastPendingTools =
                        pendingProcess.LastOrDefault() is ProcessToolInput lastTools ? [lastTools.Tools] : [];
                    if (WebToolPresentation.HandleSpecial(renderBlock, lastPendingTools, markupTools)) continue;
                    if (message.InlineAgents.Count > 0 && renderBlock is MarkupUnitBlock subagent
                        && ServerSubagents.Batch(subagent.Unit.Source) is { } batch)
                    {
                        var agents = message.InlineAgents.Select(a => a.Agent)
                            .Where(a => a.Id.StartsWith("server:" + batch + ":", StringComparison.Ordinal)).ToArray();
                        if (agents.Length > 0)
                        {
                            if (placed.Add(batch)) AddAgents(batch, agents);
                            continue;
                        }
                    }
                    if (renderBlock is MarkupUnitBlock markup && WebToolPresentation.IsTool(markup))
                    {
                        var unit = markup.Unit;
                        if (unit.ToolCallId is { } callId)
                        {
                            if (!seenWebCalls.Add(callId)) continue;
                            if (completeWebCalls?.GetValueOrDefault(callId) is { } complete)
                            {
                                unit = complete;
                                markup = markup with { Unit = complete };
                            }
                        }
                        if (message.ServerToolResults.TryGetValue(unit.ToolCallId ?? markup.Key, out var result))
                        {
                            unit = result;
                            markup = markup with { Unit = result };
                        }
                        var id = unit.ToolCallId is { } identity ? identity : $"web:{i}:{markup.SourceStart}";
                        var presentationPending = !messageDone && unit.PresentationPending && i == message.DisplayBlocks.Count - 1;
                        var webTool = WebToolPresentation.Update(message, markup, segment.WebTools, id, messageDone, presentationPending);
                        markupTools[id] = markup;
                        RecordSlides(unit);
                        AddPendingTools([webTool]);
                        continue;
                    }
                    if (IsVisuallyEmptyBlock(renderBlock)) continue;
                    FlushProcess(hasFollowingBody: true);
                    if (precedingRun is { NeedsProseSignal: true } && followingProse[precedingRun] < 240)
                        followingProse[precedingRun] += CountProseCharacters([renderBlock]);
                    switch (renderBlock)
                    {
                        case MarkupUnitBlock otherMarkup:
                            rows.Add(new MarkupRow(message, otherMarkup, i));
                            break;
                        case ParagraphBlock heading when b + 1 < document.Blocks.Count
                            && document.Blocks[b + 1] is ListBlock list
                            && UserQuestionHistory.ReadRecord(heading.Markdown, list.Markdown) is { } review:
                            rows.Add(new QuestionRecordRow(message, review, i, heading.SourceStart));
                            b++;
                            break;
                        case CodeBlock code when FenceArtifactCapture.IsUiFence(code):
                            rows.Add(new UiBlockRow(message, code, i, messageDone));
                            break;
                        case CodeBlock code when FenceArtifactCapture.IsCanvasArtifact(code, out var kind):
                            rows.Add(new ArtifactFenceRow(message, code, kind, fences.Count, i, messageDone,
                                ResolveShowCode(message, fences.Count, kind), RememberFenceChoice));
                            fences.Add(new FenceSnapshot(
                                fences.Count, code.Key, code.Language, kind, code.Code, code.LineCount,
                                code.IsClosed || messageDone));
                            break;
                        default:
                            rows.Add(new ProseRow(message, renderBlock, i));
                            break;
                    }
                }
            }
            else if (block.Thinking is { } thinking)
            {
                // 只有以「思考」开头的过程向后聚合工具与后续思考；
                // 先前已出现的纯工具调用（例如口播正文后的执行动作）不被后续思考倒吸。
                if (pendingProcess.Count > 0 && !pendingProcess.Any(step => step is ProcessThinkingInput))
                    FlushProcess(hasFollowingBody: true);
                if (thinking.Source.Contains("data-slides-id", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var unit in MolaGptMarkupSplitter.Split(thinking.Source))
                        RecordSlides(unit);
                }
                pendingProcess.Add(new ProcessThinkingInput(thinking));
            }
        }
        FlushProcess(hasFollowingBody: false);
        // Legacy answers may have a child snapshot but no dispatch offset.
        var legacy = message.InlineAgents.Where(a => a.Agent.ExternalChildId is not null && !placed.Contains(a.Agent.Id))
            .Select(a => a.Agent).ToArray();
        if (legacy.Length > 0) AddAgents("history", legacy);
        // The calls are done and the model has not come back yet. A timeline says so in its
        // header; after calls that stand on their own nothing on the page would move.
        if (message.IsStreaming && !message.IsPending && rows[^1] is ToolRunRow { IsWorking: false })
            AddTimeline("waiting", hasFollowingBody: false);
        foreach (var id in segment.WebTools.Keys.Where(id => !markupTools.ContainsKey(id)).ToArray())
            segment.WebTools.Remove(id);
        _building = true;
        try
        {
            foreach (var (run, characters) in followingProse)
            {
                run.UpdateContext(messageDone, characters);
                if (run.NeedsAutoCollapse)
                {
                    run.TryAutoCollapse(_canAutoCollapse());
                    if (run.NeedsAutoCollapse) _toolFoldTimer.Start();
                }
            }
            foreach (var key in seenTimelines)
            {
                var timeline = cachedTimelines[key];
                if (timeline.NeedsAutoCollapse)
                {
                    timeline.TryAutoCollapse(_canAutoCollapse());
                    if (timeline.NeedsAutoCollapse) _toolFoldTimer.Start();
                }
            }
        }
        finally { _building = false; }
        foreach (var gone in cachedRuns.Keys.Where(id => !seenRuns.Contains(id)).ToArray())
        {
            var removed = cachedRuns[gone];
            removed.Changed -= OnToolRunChanged;
            _changedToolRuns.Remove(removed);
            removed.Dispose();
            cachedRuns.Remove(gone);
        }
        foreach (var gone in cachedTimelines.Keys.Where(id => !seenTimelines.Contains(id)).ToArray())
        {
            var removed = cachedTimelines[gone];
            removed.Changed -= OnProcessTimelineChanged;
            _changedTimelines.Remove(removed);
            removed.Dispose();
            cachedTimelines.Remove(gone);
        }

        // Drop parses for text blocks that no longer exist, so a retry that
        // shortens the answer cannot resurrect stale rows through the cache.
        if (segment.Documents.Count > message.DisplayBlocks.Count)
        {
            foreach (var key in segment.Documents.Keys.Where(k => k >= message.DisplayBlocks.Count).ToList())
                segment.Documents.Remove(key);
        }

        // Thinking and prose can live in a later display segment than the card.
        var hasLaterActivity = false;
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            if (rows[index] is MarkupRow markup && hasLaterActivity && markup.Block.Unit.PresentationPending)
                markup.Refresh(markup.Block with { Unit = markup.Block.Unit with { PresentationPending = false } });
            if (rows[index] is MarkupRow or ThinkingRow or ProcessTimelineRow or ProseRow or ToolRunRow or SlidesCardRow) hasLaterActivity = true;
        }

        // Both flags are the view model's own rules, the same ones the WPF
        // template bound its Visibility to — the shells must not each invent
        // their own reading of "was this stopped" or "is this finished".
        if (message.ShowStoppedNotice)
            rows.Add(new StoppedRow(message));

        if (message.ShowOutputLimitNotice)
            rows.Add(new OutputLimitRow(message));

        _chat.ArtifactWorkspace.PublishFences(message, fences, live: !messageDone);
        if (message.HasActions)
        {
            var actions = segment.Actions ??= new ActionRow(message);
            rows.Add(actions);
            if (!message.IsRevealing)
                actions.LoadDeliverables(_chat, markupTools.Values,
                    () => _segments.TryGetValue(message, out var current) && current.Actions == actions);
        }
        else if (segment.Actions is not null)
        {
            segment.Actions = null;
            _chat.ArtifactWorkspace.SetOutputs(message, []);
        }

        // Only a paragraph ending exactly at the end of the last text block can grow in isolation.
        segment.ProseStart = -1;
        var last = message.DisplayBlocks.Count - 1;
        if (message.IsStreaming && last >= 0 && message.DisplayBlocks[last].Text is { } source
            && segment.Documents.TryGetValue(last, out var parsed) && ReferenceEquals(source, parsed.Source)
            && parsed.Blocks.Count > 0 && parsed.Blocks[^1] is ParagraphBlock paragraph
            && paragraph.SourceStart + paragraph.SourceLength == source.Length
            && rows[^1] is ProseRow prose && ReferenceEquals(prose.Block, paragraph)
            && !followingProse.Keys.Any(run => run.NeedsProseSignal))
            segment.ProseStart = paragraph.SourceStart;
        MarkFadingTail(message, rows);
        return rows;
    }

    /// <summary>
    /// Points the trailing fade at the block still being written, and takes it
    /// off everything else.
    ///
    /// Only the last block qualifies, and only when nothing but the action strip
    /// follows it: text that already has a tool card under it is finished text,
    /// and fading its end would suggest otherwise. The strip itself is skipped
    /// because it appears as soon as the wire closes, while the last words of
    /// the answer are still arriving.
    /// </summary>
    private static void MarkFadingTail(MessageViewModel message, List<TranscriptRow> rows)
    {
        var tail = message.IsRevealing ? TailProseIndex(rows) : -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i] is ProseRow prose) prose.IsFadingTail = i == tail;
        }
    }

    private static int TailProseIndex(List<TranscriptRow> rows)
    {
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            switch (rows[i])
            {
                case ActionRow or StoppedRow or OutputLimitRow: continue;
                case ProseRow: return i;
                default: return -1;
            }
        }

        return -1;
    }

    private bool TryUpdateProseTail(MessageViewModel message, Segment segment)
    {
        var index = message.DisplayBlocks.Count - 1;
        if (!segment.TailOnly || segment.DisplayRevision != message.DisplayRevision || segment.ProseStart < 0
            || index < 0 || segment.Rows[^1] is not ProseRow { Block: ParagraphBlock prior } row
            || message.DisplayBlocks[index].StreamingSuffix(prior.SourceStart + prior.SourceLength) is not { } suffix
            || suffix.AsSpan().ContainsAny('\r', '\n')) return false;

        // A line break or a new non-paragraph block needs all the normal list, fence and tool handling.
        var tail = MessageDocumentParser.Parse(prior.Markdown + suffix);
        if (tail.Blocks is not [ParagraphBlock paragraph] || paragraph.SourceStart != 0
            || paragraph.SourceLength != tail.Source.Length || IsVisuallyEmptyBlock(paragraph)) return false;
        row.Refresh(paragraph with { SourceStart = segment.ProseStart });
        this[segment.Start + segment.Rows.Count - 1] = row;
        return true;
    }

    /// <summary>
    /// Replaces a message's rows with the minimum number of collection events.
    ///
    /// The shared prefix is kept by reference — those containers are already
    /// realized and on screen. Only the tail, which is where a streaming delta
    /// lands, is torn down and rebuilt.
    /// </summary>
    private void Splice(MessageViewModel message, Segment segment)
    {
        if (TryUpdateProseTail(message, segment)) return;
        var toolHeights = segment.Rows.OfType<ToolRunRow>().ToDictionary(run => run, run => run.EstimatedHeight);
        var timelineHeights = segment.Rows.OfType<ProcessTimelineRow>().ToDictionary(row => row, row => row.EstimatedHeight);
        var next = Build(message, segment);
        var previous = segment.Rows;

        List<int>? grown = null;
        var shared = 0;
        var max = Math.Min(previous.Count, next.Count);
        while (shared < max
               && string.Equals(previous[shared].Key, next[shared].Key, StringComparison.Ordinal)
            && (previous[shared] is not SubagentRow prior || next[shared] is SubagentRow updated && prior.Agents.SequenceEqual(updated.Agents)))
        {
            shared++;
        }

        // Carry the already-realized rows forward so their containers survive.
        // A carried row is the one still on screen, so anything it read off the
        // message when it was built has to be read again here — the freshly
        // built replacement is about to be thrown away.
        for (var i = 0; i < shared; i++)
        {
            var carried = previous[i];
            if (carried is HeaderRow header) header.Refresh();
            if (carried is MarkupRow markup && next[i] is MarkupRow replacement)
                markup.Refresh(replacement.Block);
            if (carried is ArtifactFenceRow artifact && next[i] is ArtifactFenceRow nextArtifact)
                artifact.Refresh(nextArtifact);
            if (carried is SlidesCardRow slides && next[i] is SlidesCardRow nextSlides)
                slides.Refresh(nextSlides);
            if (carried is UiBlockRow ui && next[i] is UiBlockRow nextUi && ui.Refresh(nextUi))
                (grown ??= new List<int>()).Add(i);
            if (carried is ProseRow prose && next[i] is ProseRow nextProse && prose.Refresh(nextProse.Block))
                (grown ??= new List<int>()).Add(i);
            if (carried is ToolRunRow toolRun && (_changedToolRuns.Contains(toolRun)
                || toolHeights.TryGetValue(toolRun, out var oldHeight) && Math.Abs(oldHeight - toolRun.EstimatedHeight) > 0.5))
                (grown ??= new List<int>()).Add(i);
            if (carried is ProcessTimelineRow timeline && (_changedTimelines.Contains(timeline)
                || timelineHeights.TryGetValue(timeline, out var oldTimelineHeight) && Math.Abs(oldTimelineHeight - timeline.EstimatedHeight) > 0.5))
                (grown ??= new List<int>()).Add(i);
            next[i] = carried;
        }

        // After the carry, so a row that has just stopped being the tail has the
        // flag cleared on the instance that is actually still on screen.
        MarkFadingTail(message, next);

        for (var i = previous.Count - 1; i >= shared; i--)
            RemoveAt(segment.Start + i);

        for (var i = shared; i < next.Count; i++)
            Insert(segment.Start + i, next[i]);

        // A carried row that grew in place tells the list so, as a replace of
        // itself. When its container is on screen the panel would notice the new
        // height anyway; when it is not — dropped by the panel mid-growth — it
        // has no container to report anything, and the panel would go on
        // believing its old height with rows missing from view. A replaced tail
        // used to make this signal implicitly on every delta.
        if (grown is not null)
        {
            foreach (var i in grown) this[segment.Start + i] = next[i];
        }

        var delta = next.Count - previous.Count;
        segment.Rows = next;
        _changedToolRuns.RemoveWhere(run => ReferenceEquals(run.Message, message));
        _changedTimelines.RemoveWhere(timeline => ReferenceEquals(timeline.Message, message));
        ShiftFrom(_order.IndexOf(message) + 1, delta);
    }
}
