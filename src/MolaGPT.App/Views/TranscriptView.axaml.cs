using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MolaGPT.App.Rendering;
using MolaGPT.Core.Models;
using MolaGPT.Desktop.Services;
using MolaGPT.Storage;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public partial class TranscriptView : UserControl
{
    private void OnStopDispatch(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SubagentRow { Agents: [var task] } }
            || TopLevel.GetTopLevel(this) is not MainWindow { DataContext: MainViewModel main } owner
            || main.Chat.ConversationId is not { } parent) return;
        try { main.Composer.StopDispatchTask(parent, task.Id); }
        catch (InvalidOperationException ex) { owner.NotificationCenter.Error("无法停止任务", ex.Message, "dispatch-action"); }
    }

    private async void OnOpenTasks(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ChatViewModel chat || sender is not Button { DataContext: SubagentRow row }) return;
        if (row.Agents is [{ ConversationId: { } id }] && TopLevel.GetTopLevel(this) is MainWindow { DataContext: MainViewModel main })
            await main.OpenConversationAsync(id);
        else chat.InspectTasks(row.Agents);
    }

    private async void OnOpenDelivery(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeliveryCard card } button ||
            TopLevel.GetTopLevel(this) is not MainWindow { DataContext: MainViewModel main } owner ||
            DataContext is not ChatViewModel chat || chat != main.Chat) return;
        button.IsEnabled = false;
        try
        {
            var item = await card.GetFileAsync(chat, owner);
            if (item != null && chat.Artifacts.Contains(item)) main.OpenArtifact(item);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException
                                   or OperationCanceledException or InvalidOperationException)
        {
            owner.NotificationCenter.Warning("无法预览文件", ex.Message, key: "delivery-preview");
        }
        finally { button.IsEnabled = true; }
    }

    public static readonly StyledProperty<bool> AllowMessageEditingProperty =
        AvaloniaProperty.Register<TranscriptView, bool>(nameof(AllowMessageEditing));
    public static readonly StyledProperty<bool> IsRoleChatProperty =
        AvaloniaProperty.Register<TranscriptView, bool>(nameof(IsRoleChat));
    public bool AllowMessageEditing { get => GetValue(AllowMessageEditingProperty); set => SetValue(AllowMessageEditingProperty, value); }
    public bool IsRoleChat { get => GetValue(IsRoleChatProperty); set => SetValue(IsRoleChatProperty, value); }
    private const double WheelLinePixels = 32;
    private const double ScrollSpringFrequency = 20;
    private const double ScrollSettleEpsilon = 0.75;
    private const double ScrollSettleVelocity = 40;
    private const double ScrollMaxFrameSeconds = 0.05;
    private const double ScrollWriteEpsilon = 0.25;
    private const double ScrollCorrectionEpsilon = 0.5;
    private const double BottomStickTolerance = 48;
    private const double OlderLoadTrigger = 240;
    private const int OlderLoadBatch = 20;
    private const double JumpSeconds = 0.42;

    private ChatViewModel? _chat;
    private TranscriptSource? _rows;
    private ScrollViewer? _scroll;

    /// <summary>
    /// Whether new content should pull the viewport down.
    ///
    /// This is the flag three earlier WPF attempts got wrong, so it is worth
    /// being explicit: it is owned by the user, not by the renderer. Anything
    /// that scrolls on the user's behalf must check it *before* moving, not
    /// after — a jump that fires first and asks later is exactly what made the
    /// old list snap back to the bottom while someone was reading.
    /// </summary>
    private bool _followBottom = true;

    /// <summary>Offset this view asked for. A ScrollChanged carrying it is our
    /// own move, and must not be mistaken for the user scrolling away.</summary>
    private double? _expectedOffset;

    private CancellationTokenSource? _settleCts;
    private bool _wheelAnimating;
    private bool _wheelFrameRequested;
    private double _wheelCurrent;
    private double _wheelVelocity;
    private double _wheelTarget;
    private long _wheelLastFrame;
    private bool _olderLoadQueued;
    private bool _loadingOlder;
    private bool _jumping;
    private bool _jumpFrameRequested;
    private double _jumpFrom;
    private DateTime _jumpStart;

    public TranscriptView()
    {
        InitializeComponent();

        DataContextChanged += (_, _) => Attach(DataContext as ChatViewModel);

        // Tunnel: kill follow the instant the wheel turns upward, before layout
        // has a chance to settle and re-assert the bottom.
        AddHandler(PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        HookBlockSpanningSelection();

        _scroll = PART_Scroll;
        _scroll.ScrollChanged += OnScrollChanged;
        InitializeTurnRail();
    }


    internal void SetDrawerHandlesVisible(bool visible) =>
        PART_Scroll.Padding = new Thickness(40, 18, visible ? 56 : 40, 24);

    /// <summary>Space above the jump-to-latest button, over the reserve.</summary>
    private const double JumpLatestLift = 36;

    /// <summary>
    /// How much of the view's bottom the floating composer covers. The composer
    /// grows with queued messages, attachments and multi-line input; the viewport
    /// ends where it begins, so its growth moves the last row up instead of
    /// hiding it.
    /// </summary>
    public void SetBottomReserve(double reserve)
    {
        reserve = Math.Max(0, Math.Round(reserve));
        if (Math.Abs(PART_Scroll.Margin.Bottom - reserve) < 0.5) return;
        PART_Scroll.Margin = new Thickness(0, 0, 0, reserve);
        PART_JumpLatest.Margin = new Thickness(0, 0, 0, reserve + JumpLatestLift);
        PART_TurnRail.Margin = new Thickness(TurnRailEdge, TurnRailTop, 0, reserve + TurnRailBottomGap);
    }

    // ---- wiring ------------------------------------------------------------

    private void Attach(ChatViewModel? chat)
    {
        PART_LoadingSkeleton.IsVisible = false;
        CancelWheelAnimation();
        if (_chat is not null)
        {
            _chat.PropertyChanged -= OnChatPropertyChanged;
            _chat.ScrollToLatestRequested -= AnimateToBottom;
        }
        _rows?.Dispose();
        _rows = null;

        var previous = _chat;
        _chat = chat;
        if (_chat is null)
        {
            PART_Rows.ItemsSource = null;
            AttachTurns(previous, null);
            return;
        }

        _chat.PropertyChanged += OnChatPropertyChanged;
        _chat.ScrollToLatestRequested += AnimateToBottom;
        _rows = new TranscriptSource(_chat, CanAutoCollapseTools);
        _rows.CollectionChanged += (_, _) => OnRowsChanged();
        PART_Rows.ItemsSource = _rows;
        AttachTurns(previous, _chat);

        UpdateEmptyState();
        RequestScrollToEnd(force: true);
        QueueMaybeLoadOlderMessages();
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ChatViewModel.ConversationId):
                PART_NewReports.IsVisible = false;
                UpdateEmptyState();
                // A different conversation always starts pinned to the newest
                // message, whatever the user was doing in the previous one.
                DismissTransientUi();
                ReleaseTurnJump();
                _followBottom = true;
                RequestScrollToEnd(force: true);
                break;
            case nameof(ChatViewModel.IsEmpty):
            case nameof(ChatViewModel.IsConversationLoading):
                UpdateEmptyState();
                break;
        }
    }

    /// <summary>
    /// Menus and flyouts are shared by the whole transcript, but the items and
    /// content they build capture a message/row from the conversation that
    /// opened them. Clear those captures on a conversation switch so a hidden
    /// menu cannot keep a few old rows alive until it is opened again.
    /// </summary>
    private void DismissTransientUi()
    {
        _messageMenu.Hide();
        _messageMenu.Items.Clear();
        _attemptsFlyout.Hide();
        _attemptsFlyout.Content = null;
        _statsFlyout?.Hide();
        _statsFlyout = null;
        _statsHoverButton = null;
        _statsPinnedButton = null;
    }

    private void UpdateEmptyState()
    {
        // Loading counts as not-empty. Opening a conversation clears Messages and
        // then awaits the database read, so for those frames the chat really is
        // empty.
        var loading = _chat?.IsConversationLoading ?? false;
        var empty = (_chat?.IsEmpty ?? true) && !loading;

        // Local messages can arrive while the cloud refresh is still running.
        PART_LoadingSkeleton.IsVisible = loading && _chat?.IsEmpty == true;

        // The whole scroller goes down, not just the rows inside it. Hiding only
        // the ItemsControl left the ScrollViewer up with the extent the
        // virtualizing panel had estimated for the conversation that just went
        // away, so a brand-new chat opened with a scrollbar down its right edge.
        PART_Rows.IsVisible = !empty;
        PART_Scroll.IsVisible = !empty;

        if (empty)
        {
            // Assigned in two other places — ScrollChanged and AnimateToBottom —
            // neither of which necessarily runs when the rows are simply taken
            // away. Left alone, "回到最新" stayed on screen over the start
            // page, pointing at a conversation that is no longer open.
            PART_JumpLatest.IsVisible = false;
            CancelWheelAnimation();
            _followBottom = true;
            _expectedOffset = null;
            if (_scroll is not null) _scroll.Offset = default;
        }

        UpdateTurnRail();
    }

    internal bool CanAutoCollapseTools() => _followBottom && !_wheelAnimating && !_jumping
        && !_selectionDragging && _selection is null && _pressedBlock is null
        && !this.GetVisualDescendants().OfType<ToolRunView>().Any(view => view.IsPointerOver)
        && !this.GetVisualDescendants().OfType<ProcessTimelineView>().Any(view => view.IsPointerOver);

    private void OnRowsChanged()
    {
        UpdateEmptyState();
        if (_followBottom) RequestScrollToEnd(force: false);
        QueueMaybeLoadOlderMessages();
    }

    // ---- scrolling ---------------------------------------------------------

    private void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_scroll is null || e.Delta.Y == 0) return;

        ReleaseTurnJump();
        if (_jumping) CancelWheelAnimation();

        var scrollable = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        if (scrollable <= 0) return;

        var origin = _wheelAnimating ? _wheelTarget : _scroll.Offset.Y;
        var next = Math.Clamp(origin - (e.Delta.Y * WheelNotchDistance), 0, scrollable);

        _followBottom = scrollable - next <= BottomStickTolerance;
        AnimateWheelTo(next);
        e.Handled = true;
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsScrollBarPart(e.Source))
        {
            CancelWheelAnimation();
            ReleaseTurnJump();
            _followBottom = false;
            return;
        }

    }

    /// <summary>
    /// Keyboard scrolling is the one user scroll the wheel and scrollbar
    /// handlers cannot see. While following, <see cref="OnScrollChanged"/>
    /// treats every extent change as the panel still measuring (see the guard
    /// there), so an upward key must clear the flag here — otherwise a streaming
    /// answer would drag the viewport back to the bottom mid-read.
    /// </summary>
    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is Visual source && source.GetSelfAndVisualAncestors()
            .Any(control => control is TextBox or SelectableTextBlock)) return;
        switch (e.Key)
        {
            case Key.Up:
            case Key.PageUp:
            case Key.Home:
                CancelWheelAnimation();
                ReleaseTurnJump();
                _followBottom = false;
                break;
            case Key.Down:
            case Key.PageDown:
            case Key.End:
                ReleaseTurnJump();
                break;
        }
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_scroll is null) return;

        FollowSelectionThroughScroll();
        UpdateTurnRail();

        var atBottom = IsNearBottom();
        // The affordance means "you have scrolled away from the newest message",
        // which is intent, not geometry: while following, a gap is just the panel
        // still measuring rows, and the button would sit on top of the message
        // being read.
        if (atBottom) PART_NewReports.IsVisible = false;
        PART_JumpLatest.IsVisible = !_jumping && !_followBottom && !atBottom && (_rows?.Count ?? 0) > 0;

        if (_loadingOlder) return;

        // Realizing a virtual row can revise the extent and make ScrollViewer
        // move the offset to preserve its anchor. That correction is external to
        // the animation even though it arrives while the animation owns ordinary
        // offset writes, so carry it into the animation's coordinate system.
        if (_wheelAnimating || _jumping)
        {
            RebaseAnimationForScrollCorrection(e);
            return;
        }

        // While following, an extent change is the virtualizing panel still
        // measuring rows, never the user. ScrollViewer's anchor correction
        // (ScrollContentPresenter.ArrangeWithAnchoring) moves the offset in the
        // very same layout pass that grows the extent, and RaiseScrollChanged
        // then aggregates both deltas into one event — so this has to be decided
        // before the offset-delta branch below. Reading that correction as a
        // user scroll is what parked a freshly opened conversation short of the
        // bottom with the jump affordance sitting over the newest message.
        //
        // The growth cannot be left to OnRowsChanged either: a thinking block or
        // a tool card grows *inside* a row whose key is position-only, so no row
        // is inserted and no collection change is raised. Prose only followed
        // because its rows are keyed by a hash of their own text and therefore
        // get swapped on every delta — following a reasoning model worked or not
        // depending on which kind of row happened to be at the bottom.
        // A viewport that shrinks from below — the composer growing, the window
        // getting shorter — keeps its top where it was, so while following the
        // newest row would slide out of view.
        if (_followBottom
            && (Math.Abs(e.ExtentDelta.Y) > ScrollCorrectionEpsilon || e.ViewportDelta.Y < -ScrollCorrectionEpsilon)
            && (e.ExtentDelta.Y < -ScrollCorrectionEpsilon || e.OffsetDelta.Y >= -ScrollCorrectionEpsilon))
        {
            _expectedOffset = null;
            PinToBottom();
            return;
        }

        // Our own scroll: consume the expectation and leave the flag alone.
        if (_expectedOffset is { } expected && Math.Abs(_scroll.Offset.Y - expected) < 1.5)
        {
            _expectedOffset = null;
            return;
        }

        _expectedOffset = null;

        // Extent moving under a still viewport is content growing, not the user.
        if (Math.Abs(e.ExtentDelta.Y) > 0.5 && Math.Abs(e.OffsetDelta.Y) < 0.5) return;

        if (Math.Abs(e.OffsetDelta.Y) > 0.5)
        {
            CancelWheelAnimation();
            _followBottom = atBottom;
        }
        else if (atBottom)
        {
            _followBottom = true;
        }

        if (atBottom) PART_NewReports.IsVisible = false;
        PART_JumpLatest.IsVisible = !_jumping && !_followBottom && !atBottom && (_rows?.Count ?? 0) > 0;
        QueueMaybeLoadOlderMessages();
    }

    private void RebaseAnimationForScrollCorrection(ScrollChangedEventArgs e)
    {
        if (_scroll is null) return;

        // Content growing below the fold is the one thing the branch above would
        // have caught, and it is unreachable for as long as an animation owns the
        // viewport. A tool card that fills in its arguments grows *inside* a row,
        // so no row is inserted and nothing else will replay it: the growth is
        // simply lost, and a wheel aimed at the bottom settles on the bottom as it
        // was when the wheel turned — short by exactly what the card gained, with
        // no "回到最新" offered because the gap stays inside BottomStickTolerance.
        //
        // So carry the growth into the destination, the same way the offset
        // corrections below are carried. Only while following: a reader who
        // wheeled upwards must not be dragged after the new content. The jump
        // animation needs nothing here — it re-reads the bottom every frame.
        if (_followBottom && _wheelAnimating && Math.Abs(e.ExtentDelta.Y) > ScrollCorrectionEpsilon)
            _wheelTarget = Math.Max(0, _wheelTarget + e.ExtentDelta.Y);

        double correction;
        if (_expectedOffset is { } expected)
        {
            correction = _scroll.Offset.Y - expected;
            _expectedOffset = null;
        }
        else
        {
            // A separate extent/anchor event can follow the event for our own
            // write. In that case OffsetDelta is the correction itself.
            correction = Math.Abs(e.ExtentDelta.Y) > ScrollCorrectionEpsilon
                ? e.OffsetDelta.Y
                : 0;
        }

        if (Math.Abs(correction) <= ScrollCorrectionEpsilon)
            return;

        if (_wheelAnimating)
        {
            _wheelCurrent += correction;
            _wheelTarget += correction;
        }

        if (_jumping)
            _jumpFrom += correction;
    }

    private void QueueMaybeLoadOlderMessages()
    {
        if (_olderLoadQueued || _loadingOlder || _chat is not { HasOlderMessages: true }) return;
        _olderLoadQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _olderLoadQueued = false;
            MaybeLoadOlderMessages();
        }, DispatcherPriority.Loaded);
    }

    private void MaybeLoadOlderMessages()
    {
        if (_loadingOlder || _chat is not { HasOlderMessages: true } || _scroll is null || _rows is null) return;

        var scrollable = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        if (scrollable > 0 && _scroll.Offset.Y > OlderLoadTrigger) return;

        _loadingOlder = true;
        try
        {
            var previousCount = _rows.Count;
            var previousOffset = _scroll.Offset.Y;
            if (_chat.LoadOlderMessages(OlderLoadBatch) <= 0) return;

            // ScrollContentPresenter can have no anchor at the top. Restore
            // the old row's absolute position, also when it did anchor.
            var added = _rows.Count - previousCount;
            if (added > 0 && previousCount > 0 && scrollable > 0
                && PART_Rows.ItemsPanelRoot is StableVirtualizingStackPanel panel)
            {
                panel.PreparePrepend(added);
                _scroll.UpdateLayout();
                var shift = panel.TopOf(added);
                SetScrollOffset(previousOffset + shift);
                if (_wheelAnimating)
                {
                    _wheelCurrent += shift;
                    _wheelTarget += shift;
                }
            }
        }
        finally
        {
            _loadingOlder = false;
        }

        if (_chat.HasOlderMessages)
        {
            scrollable = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            if (scrollable <= 0 || _scroll.Offset.Y <= OlderLoadTrigger)
                QueueMaybeLoadOlderMessages();
        }
    }

    private bool IsNearBottom()
    {
        if (_scroll is null) return true;
        var remaining = _scroll.Extent.Height - _scroll.Viewport.Height - _scroll.Offset.Y;
        return remaining <= BottomStickTolerance;
    }

    private double WheelNotchDistance
    {
        get
        {
            _ = SystemParametersInfoW(0x0068, 0, out var lines, 0);
            return lines > 0 ? lines * WheelLinePixels : _scroll?.Viewport.Height ?? 0;
        }
    }

    private void AnimateWheelTo(double target)
    {
        _wheelTarget = target;
        AnimationPerformanceTrace.UpdateWheelTarget(target);
        if (_wheelAnimating) return;

        _wheelCurrent = _scroll?.Offset.Y ?? target;
        _wheelVelocity = 0;
        _wheelLastFrame = Stopwatch.GetTimestamp();
        _wheelAnimating = true;
        AnimationPerformanceTrace.BeginWheel(
            _chat?.ConversationId,
            _wheelCurrent,
            target,
            _rows?.Count ?? 0);
        RequestWheelFrame();
    }

    private void RequestWheelFrame()
    {
        if (_wheelFrameRequested || !_wheelAnimating) return;
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            CancelWheelAnimation();
            return;
        }

        _wheelFrameRequested = true;
        topLevel.RequestAnimationFrame(AnimateWheelFrame);
    }

    private void AnimateWheelFrame(TimeSpan _)
    {
        _wheelFrameRequested = false;
        if (!_wheelAnimating || _scroll is null) return;

        var now = Stopwatch.GetTimestamp();
        var rawInterval = Stopwatch.GetElapsedTime(_wheelLastFrame, now).TotalSeconds;
        var dt = Math.Clamp(rawInterval, 0, ScrollMaxFrameSeconds);
        _wheelLastFrame = now;
        AnimationPerformanceTrace.WheelFrame(rawInterval * 1000);

        var scrollable = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        var target = Math.Clamp(_wheelTarget, 0, scrollable);
        var clamped = Math.Clamp(_wheelCurrent, 0, scrollable);
        if (clamped != _wheelCurrent)
        {
            _wheelCurrent = clamped;
            _wheelVelocity = 0;
        }

        var offset = _wheelCurrent - target;
        if (Math.Abs(offset) <= ScrollSettleEpsilon
            && Math.Abs(_wheelVelocity) <= ScrollSettleVelocity)
        {
            SetScrollOffset(target);
            CancelWheelAnimation("settled");
            if (target <= OlderLoadTrigger) QueueMaybeLoadOlderMessages();
            return;
        }

        var decay = Math.Exp(-ScrollSpringFrequency * dt);
        var a = _wheelVelocity + (ScrollSpringFrequency * offset);
        _wheelCurrent = target + ((offset + (a * dt)) * decay);
        _wheelVelocity = (_wheelVelocity - (ScrollSpringFrequency * a * dt)) * decay;

        SetScrollOffset(_wheelCurrent);
        RequestWheelFrame();
    }

    private void SetScrollOffset(double offset)
    {
        if (_scroll is null) return;
        if (Math.Abs(_scroll.Offset.Y - offset) <= ScrollWriteEpsilon) return;
        _expectedOffset = offset;
        _scroll.Offset = _scroll.Offset.WithY(offset);
        AnimationPerformanceTrace.WheelOffsetWritten();
    }

    private void CancelWheelAnimation(string reason = "cancelled")
    {
        var wasWheelAnimating = _wheelAnimating;
        _wheelAnimating = false;
        _wheelVelocity = 0;
        _jumping = false;
        if (wasWheelAnimating)
            AnimationPerformanceTrace.EndWheel(_scroll?.Offset.Y ?? _wheelCurrent, reason);
    }

    private static bool IsScrollBarPart(object? source) =>
        source is Visual visual
        && visual.GetSelfAndVisualAncestors().Any(x => x is Thumb or RepeatButton);

    private void OnJumpToLatest(object? sender, RoutedEventArgs e) => AnimateToBottom();

    private void AnimateToBottom()
    {
        if (_scroll is null) return;

        // Waiting for the first frame would leave the affordance over the
        // transcript for the whole 0.42 s jump, and the early return below can
        // finish without any ScrollChanged at all.
        PART_JumpLatest.IsVisible = false;
        CancelWheelAnimation();
        ReleaseTurnJump();
        _jumpTarget = null;

        var bottom = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        if (bottom - _scroll.Offset.Y <= 1)
        {
            _followBottom = true;
            return;
        }

        _jumpFrom = _scroll.Offset.Y;
        _jumpStart = DateTime.UtcNow;
        _jumping = true;
        RequestJumpFrame();
    }

    private void RequestJumpFrame()
    {
        if (_jumpFrameRequested || !_jumping) return;
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            _jumping = false;
            return;
        }

        _jumpFrameRequested = true;
        topLevel.RequestAnimationFrame(AnimateJumpFrame);
    }

    private void AnimateJumpFrame(TimeSpan frameTime)
    {
        _jumpFrameRequested = false;
        if (!_jumping || _scroll is null) return;

        // The virtualizing panel revises its estimated extent while rows are
        // realized. Re-read the destination every frame, but keep a fixed time
        // curve so a moving target cannot make the animation settle early.
        var destination = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        if (_jumpTarget is { } turn)
        {
            if (OffsetOf(turn) is not { } offset)
            {
                _jumping = false;
                _jumpTarget = null;
                return;
            }
            destination = offset;
        }
        var progress = Math.Clamp(
            (DateTime.UtcNow - _jumpStart).TotalSeconds / JumpSeconds, 0, 1);
        var eased = 1 - Math.Pow(1 - progress, 3);

        SetScrollOffset(_jumpFrom + ((destination - _jumpFrom) * eased));

        if (progress >= 1)
        {
            _jumping = false;
            if (_jumpTarget is { } landed)
            {
                _jumpTarget = null;
                _ = SettleOnMessageAsync(landed);
                return;
            }
            _followBottom = true;
            RequestScrollToEnd(force: true);
            return;
        }

        RequestJumpFrame();
    }

    /// <summary>
    /// Corrects back to the bottom, twice: once now, and once after the layout
    /// pass that triggered it has finished.
    ///
    /// Both are needed. The immediate write keeps the viewport pinned frame by
    /// frame, but ScrollViewer clamps it against the extent as it stands at that
    /// instant, and the same pass can still grow the content further — which
    /// left the transcript settling a row or two short of the bottom.
    ///
    /// Deliberately not <see cref="RequestScrollToEnd"/>: this runs from inside
    /// a ScrollChanged that fires again for the next growth, so the settling
    /// loop's job is already being done by the event stream. Starting one here
    /// would cancel and restart a task per delta for no benefit.
    /// </summary>
    private void PinToBottom()
    {
        Pin();

        if (_pinQueued) return;
        _pinQueued = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _pinQueued = false;
                if (_followBottom) Pin();
            },
            DispatcherPriority.Loaded);

        void Pin()
        {
            if (_scroll is null) return;

            var target = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            if (Math.Abs(_scroll.Offset.Y - target) <= 0.5) return;

            _expectedOffset = target;
            _scroll.Offset = _scroll.Offset.WithY(target);
        }
    }

    private bool _pinQueued;

    private void RequestScrollToEnd(bool force)
    {
        if (!force && !_followBottom) return;

        CancelWheelAnimation();
        _settleCts?.Cancel();
        _settleCts = new CancellationTokenSource();
        _ = ScrollToEndConvergentAsync(_settleCts.Token);
    }

    /// <summary>
    /// Scrolls to the end and keeps re-checking until the extent stops moving.
    ///
    /// One pass is not enough: rows realize over several frames and each batch
    /// revises the estimated extent, so a single jump lands short. The loop
    /// re-reads <see cref="_followBottom"/> every iteration, which is what lets
    /// the user interrupt a still-settling conversation by scrolling up — the
    /// behaviour that was missing before.
    /// </summary>
    private async Task ScrollToEndConvergentAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 16 && !ct.IsCancellationRequested; attempt++)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (ct.IsCancellationRequested || !_followBottom || _scroll is null) return;

            var extentBefore = _scroll.Extent.Height;
            var target = Math.Max(0, extentBefore - _scroll.Viewport.Height);

            if (Math.Abs(_scroll.Offset.Y - target) > 0.5)
            {
                _expectedOffset = target;
                _scroll.Offset = _scroll.Offset.WithY(target);
            }

            await Task.Delay(16, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested || _scroll is null) return;

            // Converged: nothing new realized, so the bottom we found is real.
            if (Math.Abs(_scroll.Extent.Height - extentBefore) < 1) return;
        }
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(
        uint action,
        uint parameter,
        out int value,
        uint update);

    // ---- row actions -------------------------------------------------------

    /// <summary>Raised for actions the composer owns rather than the row.</summary>
    public event EventHandler<MessageViewModel>? RetryRequested;
    public event EventHandler<MessageViewModel>? EditRequested;
    public event EventHandler<MessageViewModel>? ForkRequested;
    public event EventHandler<MessageViewModel>? BranchToConversationRequested;
    public event EventHandler<string>? StopTaskRequested;
    public event EventHandler<MessageViewModel>? ContinueRequested;
    public event Action<MessageViewModel, int>? BranchSelectionRequested;
    public event EventHandler<SlidesCardRow>? OpenSlidesRequested;
    public event EventHandler<SlidesCardRow>? DownloadSlidesRequested;

    /// <summary>
    /// One menu for the whole transcript, rebuilt per click.
    ///
    /// It was a fresh <c>ContextMenu</c> assigned to <c>anchor.ContextMenu</c>
    /// each time, which is two bugs in one line: the rows are not recycled, so
    /// every 「更多」 button in a long conversation kept its own menu alive, and
    /// assigning ContextMenu also bound the menu to right-click on that button
    /// for the rest of the session. A MenuFlyout is also the presenter the theme
    /// actually styles — a ContextMenu renders in its own template and picked up
    /// none of the app's menu rules.
    /// </summary>
    private readonly MenuFlyout _messageMenu = new() { Placement = PlacementMode.BottomEdgeAlignedRight };
    private readonly Flyout _attemptsFlyout = new() { Placement = PlacementMode.TopEdgeAlignedLeft };

    private void OnChooseAttempt(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TranscriptRow row } anchor
            || row.Message.RetryAttempts is not { Count: > 1 } attempts || row.Message.HistoryLocked) return;
        var panel = new StackPanel { Spacing = 8 };
        for (var i = 0; i < attempts.Count; i++)
        {
            var index = i;
            var attempt = attempts[i];
            var preview = attempt.Content.Replace("\r", "", StringComparison.Ordinal).Trim();
            if (preview.Length > 260) preview = preview[..260] + "…";
            var content = new StackPanel { Spacing = 5 };
            content.Children.Add(new TextBlock { Text = $"版本 {i + 1}" + (i == row.Message.RetryCurrentIndex ? " · 当前" : ""),
                FontWeight = FontWeight.SemiBold });
            content.Children.Add(new TextBlock { Text = preview.Length > 0 ? preview : "空回复", TextWrapping = TextWrapping.Wrap });
            var choose = new Button { Content = content, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 10) };
            choose.Classes.Add("outline");
            choose.Click += (_, _) => { row.Message.ChooseAttempt(index); _attemptsFlyout.Hide(); };
            panel.Children.Add(choose);
        }
        _attemptsFlyout.FlyoutPresenterClasses.Add("molaflyout");
        _attemptsFlyout.Content = new Border { Classes = { "flyoutsurface" }, Padding = new Thickness(12),
            Child = new ScrollViewer { Content = panel, Width = 390, MaxHeight = 460, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } };
        _attemptsFlyout.ShowAt(anchor);
    }

    private void OnMessageMore(object? sender, RoutedEventArgs e)
    {
        if (!AllowMessageEditing || sender is not Control { DataContext: TranscriptRow row } anchor) return;
        var message = row.Message;

        _messageMenu.Items.Clear();
        _messageMenu.Items.Add(MenuEntry("编辑", () => EditRequested?.Invoke(this, message)));
        if (message.Role == "assistant" && message.IsLatestAssistant
            && (message.RequestError?.IsPausedWork == true ? message.IsWorkContinuationAvailable : message.FullContent.Length > 0))
            _messageMenu.Items.Add(MenuEntry(message.RequestError?.IsPausedWork == true ? "继续任务" : "续写",
                () => ContinueRequested?.Invoke(this, message)));
        _messageMenu.Items.Add(new MenuItem { Header = "-" });
        _messageMenu.Items.Add(MenuEntry("从此处建立分支", () => ForkRequested?.Invoke(this, message)));
        _messageMenu.Items.Add(MenuEntry("分支为新对话", () => BranchToConversationRequested?.Invoke(this, message)));
        _messageMenu.ShowAt(anchor);
    }

    private void OnBranchToConversation(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ChatViewModel { CanBranch: true } && sender is Control { DataContext: TranscriptRow row })
            BranchToConversationRequested?.Invoke(this, row.Message);
    }

    internal void RequestOpenSlides(SlidesCardRow row) => OpenSlidesRequested?.Invoke(this, row);

    internal void RequestDownloadSlides(SlidesCardRow row) => DownloadSlidesRequested?.Invoke(this, row);

    private void OnStopTask(object? sender, RoutedEventArgs e)
    {
        // Inside the card's header: without this the click would also fold the card.
        e.Handled = true;
        var id = (sender as Control)?.DataContext switch
        {
            ToolRow row => row.Tool.BackgroundTaskId,
            ToolCallViewModel tool => tool.BackgroundTaskId,
            _ => null
        };
        if (id is not null)
            StopTaskRequested?.Invoke(this, id);
    }

    private static MenuItem MenuEntry(string header, Action invoke)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => invoke();
        return item;
    }

    private void OnRetry(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TranscriptRow row })
            RetryRequested?.Invoke(this, row.Message);
    }

    private void OnPreviousBranch(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TranscriptRow row })
            BranchSelectionRequested?.Invoke(row.Message, -1);
    }

    private void OnNextBranch(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TranscriptRow row })
            BranchSelectionRequested?.Invoke(row.Message, 1);
    }

    /// <summary>当前打开的响应统计浮窗，以及因悬浮/点击分别持有多久的那个按钮。</summary>
    private Flyout? _statsFlyout;
    private Button? _statsHoverButton;
    private Button? _statsPinnedButton;

    /// <summary>鼠标移入统计按钮即弹出浮窗；移开则关闭，除非已被点击固定。</summary>
    private void OnStatsPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not TranscriptRow row) return;
        // 已有固定显示的浮窗时以它为准，避免悬浮把固定的那个挤掉。
        if (_statsPinnedButton is not null) return;
        if (ReferenceEquals(_statsHoverButton, button)) return;
        ShowStatsFlyout(button, row.Message, pinned: false);
    }

    private void OnStatsPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is not Button button) return;
        if (!ReferenceEquals(_statsHoverButton, button)) return;
        _statsHoverButton = null;
        if (_statsPinnedButton is not null) return;
        _statsFlyout?.Hide();
    }

    /// <summary>
    /// 点击按钮切换固定显示：第一次点击固定，再次点击关闭；点击别处由
    /// flyout 的 light-dismiss 关闭，并在这里同步清掉固定状态。
    /// </summary>
    private void OnShowStats(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not TranscriptRow row) return;
        if (ReferenceEquals(_statsPinnedButton, button))
        {
            _statsPinnedButton = null;
            _statsFlyout?.Hide();
            return;
        }
        // 悬浮已经打开了同一个浮窗时只加锁，避免关掉再重开闪一下。
        if (_statsFlyout is not null && ReferenceEquals(_statsHoverButton, button))
            _statsPinnedButton = button;
        else
            ShowStatsFlyout(button, row.Message, pinned: true);
    }

    private void ShowStatsFlyout(Button button, MessageViewModel message, bool pinned)
    {
        var flyout = BuildStatsFlyout(message);
        // Standard 会抢焦点，在本视图里会让浮窗开不出来；Transient 不抢焦点，
        // 悬浮与点击固定都用它。点击别处关闭由 popup 的 light-dismiss 负责。
        flyout.ShowMode = FlyoutShowMode.Transient;
        // 浮窗默认走窗口 overlay 层，而 overlay 会盖住整个窗口并接管指针：按钮
        // 在浮窗打开的瞬间就收到 PointerExited，我们一关浮窗它又 PointerEntered，
        // 于是以每帧一次的频率来回触发（实测 entered/exited 每 ~12ms 交替）。
        // 让指针事件穿透到按钮本身，悬浮状态就只在真正移开时才变化。
        flyout.OverlayInputPassThroughElement = button;
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_statsFlyout, flyout)) _statsFlyout = null;
            if (ReferenceEquals(_statsHoverButton, button)) _statsHoverButton = null;
            if (ReferenceEquals(_statsPinnedButton, button)) _statsPinnedButton = null;
        };
        _statsFlyout?.Hide();
        _statsFlyout = flyout;
        _statsHoverButton = pinned ? null : button;
        _statsPinnedButton = pinned ? button : null;
        FlyoutBase.SetAttachedFlyout(button, flyout);
        FlyoutBase.ShowAttachedFlyout(button);
    }

    /// <summary>
    /// 两列网格：标签右对齐、数值左对齐且用等宽字体，所以每一行的数值都从同一条
    /// 竖线开始。顺序为模型、TTFT、Tokens、平均速度，缺失的行自动省略。
    /// </summary>
    private Flyout BuildStatsFlyout(MessageViewModel message)
    {
        var rows = new List<(string Label, string Value)>(4);
        if (message.ModelLabel is { Length: > 0 } model) rows.Add(("模型", model));
        if (_chat?.GetRoutedModelLabel(message) is { Length: > 0 } routed && routed != message.ModelLabel)
            rows.Add(("使用模型", routed));
        if (message.FirstTokenText is { } ttft) rows.Add(("首字延迟", ttft));
        if (message.TokensText is { } tokens) rows.Add(("Tokens", tokens));
        if (message.Usage?.CacheReadTokens is { } cacheRead) rows.Add(("缓存命中", $"{cacheRead:N0} tokens"));
        if (message.Usage?.TotalTokens is { } total) rows.Add(("合计", $"{total:N0} tokens"));
        if (message.CostText is { } cost) rows.Add(("费用", cost));
        if (message.SpeedText is { } speed) rows.Add(("生成速度", speed));
        if (rows.Count == 0) rows.Add(("响应统计", "无数据"));

        IBrush? labelBrush = null;
        if (this.TryFindResource("Brush.Text.Muted", ActualThemeVariant, out var brush)
            && brush is IBrush muted)
        {
            labelBrush = muted;
        }
        FontFamily? mono = null;
        if (this.TryFindResource("Font.Mono", ActualThemeVariant, out var resource)
            && resource is FontFamily family)
        {
            mono = family;
        }

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto"),
            RowDefinitions = new RowDefinitions(string.Join(',', Enumerable.Repeat("Auto", rows.Count)))
        };
        for (var i = 0; i < rows.Count; i++)
        {
            var label = new TextBlock
            {
                Text = rows[i].Label,
                FontSize = 12,
                Foreground = labelBrush,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 14, 1)
            };
            var value = new SelectableTextBlock
            {
                Text = rows[i].Value,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 1)
            };
            if (mono is not null) value.FontFamily = mono;
            Grid.SetRow(label, i);
            Grid.SetColumn(label, 0);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            grid.Children.Add(label);
            grid.Children.Add(value);
        }

        return new Flyout
        {
            Placement = PlacementMode.Top,
            Content = grid
        };
    }

    /// <summary>
    /// Drops the turn's whole source list out of the chip it hides behind.
    /// Rows open in the system browser, not in-app: these URLs come from a
    /// search the model ran, so nothing here should render remote content
    /// inside the window.
    /// </summary>
    private void OnShowAllSources(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TranscriptRow row } anchor) return;
        if (row.Message.Sources is not { Count: > 0 } sources) return;

        var citations = new List<Citation>(sources.Count);
        foreach (var source in sources)
        {
            citations.Add(new Citation(
                SourceReference.SiteOf(source.Url),
                source.Title,
                source.Url,
                source.PublishedDate));
        }

        CitationPill.ShowList(anchor, citations);
    }

    /// <summary>The one-tap fix on a recoverable failure. The only action the
    /// view model raises today is "switch model", which is the header's job.</summary>
    private void OnErrorAction(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TranscriptRow row })
            ErrorActionRequested?.Invoke(this, row.Message);
    }

    private void OnResumePausedWork(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TranscriptRow row } && row.Message.IsWorkContinuationAvailable)
            ContinueRequested?.Invoke(this, row.Message);
    }

    private void OnRawError(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TranscriptRow row }
            || row.Message.RequestError?.RawDetails is not { Length: > 0 } details
            || TopLevel.GetTopLevel(this) is not Window owner) return;

        var dialog = new MolaDialogWindow("原始错误")
        {
            Width = 660, Height = 380, MaxWidth = double.PositiveInfinity,
            SizeToContent = SizeToContent.Manual, CanResize = true
        };
        var text = new TextBox
        {
            Text = details, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(20, 12, 20, 20), Classes = { "field" }
        };
        ScrollViewer.SetVerticalScrollBarVisibility(text, ScrollBarVisibility.Auto);
        dialog.SetBody(text);
        _ = dialog.ShowDialog(owner);
    }

    public event EventHandler<MessageViewModel>? ErrorActionRequested;

    private async void OnCopyCode(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string code }) await CopyAsync(code);
    }

    private void OnToggleAssignment(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TaskNoticeRow row })
            row.Message.AssignmentCollapsed = !row.Message.AssignmentCollapsed;
    }

    private async void OnCopyMessage(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TranscriptRow row })
            await CopyAsync(row.Message.TaskNotification?.AgentMessage ?? row.Message.Content);
    }

    /// <summary>右键菜单：复制动作条后面那行性能数据。</summary>
    private async void OnCopyInlineStats(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string text }) await CopyAsync(text);
    }

    private async Task CopyAsync(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }

    /// <summary>Lets the shell hand over the store the sent-attachment chips need
    /// to re-read images after a reload. Same pattern as the header's providers.</summary>
    public void AttachAttachmentStore(AttachmentStore store) => _attachments = store;

    private AttachmentStore? _attachments;

    /// <summary>
    /// Opens a sent image full size, preferring whichever copy costs least.
    ///
    /// The three sources are not interchangeable: <c>Bytes</c> is only populated
    /// for the turn just sent, <c>LocalName</c> only for BYOK attachments the
    /// store kept, and <c>ThumbnailUrl</c> only for MolaGPT-account images. A
    /// reloaded conversation has exactly one of the last two, so all three
    /// branches are load-bearing.
    /// </summary>
    private async void OnSentAttachment(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: AttachmentChip chip }) return;
        if (!chip.HasInlinePreview) return;
        if (TopLevel.GetTopLevel(this) is not Window owner) return;

        if (chip.Bytes is { Length: > 0 } inline)
        {
            _ = ImagePreviewWindow.ShowAsync(owner, inline, chip.FileName);
            return;
        }

        if (chip.LocalName is { Length: > 0 } local
            && _attachments is { } store
            && await Task.Run(() => store.Load(local, ImageSourceLoader.MaxEncodedBytes)) is { Length: > 0 } stored)
        {
            _ = ImagePreviewWindow.ShowAsync(owner, stored, chip.FileName);
            return;
        }

        if (chip.ThumbnailUrl is { Length: > 0 } url)
            _ = ImagePreviewWindow.ShowAsync(owner, url, chip.FileName);
    }
}
