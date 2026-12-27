using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using MolaGPT.App.Views;
using MolaGPT.Desktop.Services;
using MolaGPT.ViewModels;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.App.Infrastructure;

/// <summary>
/// Decides where a notification goes. Publishers say what happened; this says
/// whether it becomes an in-app banner, a Windows toast, or waits in a queue —
/// which is what stops every call site from re-inventing the answer.
/// </summary>
internal sealed class NotificationRouter : IDisposable
{
    private const string BackgroundSummaryKey = "background-summary";

    private readonly NotificationCenter _center;
    private readonly BackgroundStreamService _backgroundStreams;
    private readonly SettingsViewModel _settings;
    private NotificationHost _host;
    private readonly AppNotificationService _system;
    private readonly MolaWindow _window;
    private MolaWindow _hostWindow;
    private readonly Func<string?> _currentConversationId;
    private readonly UserQuestionCardViewModel _questions;
    private readonly AgentApprovalCardViewModel _approvals;
    private readonly Func<string, string> _conversationTitle;
    private readonly List<AppNotification> _queued = new();
    /// <summary>Conversations whose latest Windows toast is a question still waiting.</summary>
    private readonly HashSet<string> _questionToasts = new(StringComparer.Ordinal);
    private bool _disposed;

    public NotificationRouter(
        NotificationCenter center,
        BackgroundStreamService backgroundStreams,
        SettingsViewModel settings,
        NotificationHost host,
        AppNotificationService system,
        MolaWindow window,
        Func<string?> currentConversationId,
        UserQuestionCardViewModel questions,
        AgentApprovalCardViewModel approvals,
        Func<string, string> conversationTitle)
    {
        _center = center;
        _backgroundStreams = backgroundStreams;
        _settings = settings;
        _host = host;
        _system = system;
        _window = window;
        _hostWindow = window;
        _currentConversationId = currentConversationId;
        _questions = questions;
        _approvals = approvals;
        _conversationTitle = conversationTitle;

        _center.Published += OnPublished;
        _center.Dismissed += OnDismissed;
        _backgroundStreams.TaskCompleted += OnStreamCompleted;
        _backgroundStreams.TaskFailed += OnStreamFailed;
        _questions.PendingChanged += OnQuestionPendingChanged;
        _approvals.PendingChanged += OnQuestionPendingChanged;
        MolaWindow.AnyWindowActivated += OnWindowActivated;
    }

    private void OnPublished(object? sender, AppNotification notification) =>
        Dispatcher.UIThread.Post(() => Route(notification));

    private void OnDismissed(object? sender, string key) => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed) _host.Dismiss(key);
    });

    private void Route(AppNotification notification)
    {
        if (_disposed) return;
        var concernsTurn = notification.IsAnswerCompleted || notification.IsAwaitingAnswer;
        if (concernsTurn && !_settings.EnableCompletionNotification)
        {
            Retire(notification);
            return;
        }

        if (IsForeground())
        {
            SelectHost(ActiveWindow()!);
            // Returning to the app by way of another window never fires the main
            // window's Activated, so the backlog also drains on the next thing
            // that happens while we are back in front.
            FlushQueue();

            // The user is already looking at the conversation that finished or asked —
            // but only if the main window is the one they are actually in.
            // Settings and dialogs keep the app in the foreground while hiding
            // the transcript, and a completion swallowed there is lost.
            if (concernsTurn
                && _window.IsActive
                && !string.IsNullOrEmpty(notification.ConversationId)
                && string.Equals(_currentConversationId(), notification.ConversationId, StringComparison.Ordinal))
            {
                Retire(notification);
                return;
            }

            _host.Show(WithNavigation(notification));
            return;
        }

        if (concernsTurn)
        {
            Retire(notification);
            _system.ShowSystemToast(notification.Title, notification.Body, notification.ConversationId);
            if (notification.IsAwaitingAnswer) _questionToasts.Add(notification.ConversationId!);
            else _questionToasts.Remove(notification.ConversationId!);
            return;
        }

        // Keep an already displayed progress banner current while the window
        // is inactive. New notifications and outcomes still wait for return.
        if (_host.UpdateExistingProgress(notification) && notification.Kind == NotifyKind.Progress)
            return;

        // Everything else waits. A runtime finishing its download in the
        // background is worth knowing about, but not worth a toast.
        if (!string.IsNullOrEmpty(notification.Key))
            _queued.RemoveAll(q => string.Equals(q.Key, notification.Key, StringComparison.Ordinal));
        _queued.Add(notification);
    }

    /// <summary>
    /// Takes down whatever banner this key is still showing, for the paths that
    /// deliver a notification somewhere other than the banner stack.
    ///
    /// Without this, a terminal state that gets suppressed or sent to a Windows
    /// toast leaves its own progress banner standing: the image workbench puts
    /// up a sticky 「正在后台生成」 card, and if the completion is swallowed —
    /// notifications turned off, the user already on that conversation, or the
    /// app in the background — that card never comes down.
    /// </summary>
    private void Retire(AppNotification notification)
    {
        // Progress is not an outcome; retiring it here would erase a banner that
        // is still telling the truth.
        if (notification.Kind == NotifyKind.Progress) return;
        if (!string.IsNullOrEmpty(notification.Key)) _host.Dismiss(notification.Key);
    }

    /// <summary>
    /// A notification that names a conversation gets a way to reach it, unless
    /// the publisher already supplied its own action.
    /// </summary>
    private AppNotification WithNavigation(AppNotification notification)
    {
        if (notification.Action is not null || string.IsNullOrEmpty(notification.ConversationId))
            return notification;

        var conversationId = notification.ConversationId;
        return notification with
        {
            ActionText = string.IsNullOrWhiteSpace(notification.ActionText) ? "查看" : notification.ActionText,
            Action = () => _system.NavigateTo(conversationId)
        };
    }

    private void OnStreamCompleted(object? sender, BackgroundStreamCompletedEventArgs e)
    {
        _center.Notify(new AppNotification
        {
            Key = "answer-" + e.ConversationId,
            Kind = NotifyKind.Success,
            Title = string.IsNullOrWhiteSpace(e.ConversationTitle)
                ? "回复已完成"
                : $"「{e.ConversationTitle}」回复已完成",
            Body = e.ModelLabel,
            ConversationId = e.ConversationId,
            IsAnswerCompleted = true
        });
    }

    /// <summary>
    /// Same key as the completion above, so a turn reports one outcome: a retry
    /// that succeeds replaces this banner instead of leaving a stale failure
    /// standing next to a finished answer.
    ///
    /// Deliberately <em>not</em> <see cref="AppNotification.IsAnswerCompleted"/>.
    /// Toasts are for a finished answer or a waiting question, and a failure does not
    /// get to open another road — an Error banner already stays put until it is replaced,
    /// and a failure that lands while the app is away waits in the queue and is
    /// shown on return.
    /// </summary>
    private void OnStreamFailed(object? sender, BackgroundStreamFailedEventArgs e)
    {
        _center.Notify(new AppNotification
        {
            Key = "answer-" + e.ConversationId,
            Kind = NotifyKind.Error,
            Title = string.IsNullOrWhiteSpace(e.ConversationTitle)
                ? "回复失败"
                : $"「{e.ConversationTitle}」回复失败",
            Body = string.IsNullOrWhiteSpace(e.ErrorMessage) ? e.ModelLabel : e.ErrorMessage,
            ConversationId = e.ConversationId
        });
    }

    /// <summary>
    /// A question from the model or an approval an external agent waits for. Shares the
    /// turn's key, so the answer that follows replaces it.
    /// </summary>
    private void OnQuestionPendingChanged(string conversationId)
    {
        var key = "answer-" + conversationId;
        var approving = _approvals.HasPending(conversationId);
        if (!approving && !_questions.HasPending(conversationId))
        {
            _center.Dismiss(key);
            Dispatcher.UIThread.Post(() =>
            {
                if (_questionToasts.Remove(conversationId)) _system.RemoveSystemToast(conversationId);
            });
            return;
        }

        _center.Notify(new AppNotification
        {
            Key = key,
            Kind = NotifyKind.Info,
            Title = $"「{_conversationTitle(conversationId)}」{(approving ? "待审批" : "待回答")}",
            ConversationId = conversationId,
            IsAwaitingAnswer = true
        });
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (sender is not MolaWindow window) return;
        SelectHost(window);
        FlushQueue();
    }

    private void SelectHost(MolaWindow window)
    {
        if (!window.SupportsNotificationOverlay) window = _window;
        if (ReferenceEquals(window, _hostWindow)) return;
        _hostWindow.Closed -= OnHostWindowClosed;
        var nextHost = window.NotificationContent;
        if (nextHost is null)
        {
            nextHost = new NotificationHost();
            nextHost.SetSecondaryWindowLayout(!ReferenceEquals(window, _window));
            window.NotificationContent = nextHost;
        }
        // Keep controls in their original window's layout tree. Only the
        // notification data and countdowns follow the active window.
        _host.TransferNotificationsTo(nextHost);
        _host = nextHost;
        _hostWindow = window;
        window.Closed += OnHostWindowClosed;
    }

    private void OnHostWindowClosed(object? sender, EventArgs e) =>
        SelectHost(ActiveWindow() ?? _hostWindow.Owner as MolaWindow ?? _window);

    /// <summary>
    /// Replays what happened while the app was away as one line rather than a
    /// column of stale banners.
    /// </summary>
    private void FlushQueue()
    {
        if (_queued.Count == 0) return;

        var items = _queued.ToList();
        _queued.Clear();

        if (items.Count == 1)
        {
            _host.Show(WithNavigation(items[0]));
            return;
        }

        // Collapsing into one line means none of these keys get shown on their
        // own, so their standing banners have to be retired by hand.
        foreach (var item in items) Retire(item);

        _host.Show(new AppNotification
        {
            Key = BackgroundSummaryKey,
            Kind = NotifyKind.Info,
            Title = $"共 {items.Count} 个通知",
            Body = string.Join(" · ", items.Select(i => i.Title))
        });
    }

    /// <summary>
    /// "In the foreground" means the app has the user's attention, not that this
    /// particular window does — settings and dialogs are still the app.
    /// </summary>
    private bool IsForeground() => ActiveWindow() is not null;

    private MolaWindow? ActiveWindow() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.Windows.OfType<MolaWindow>().FirstOrDefault(window => window.IsActive && window.IsVisible
                && window.WindowState != WindowState.Minimized)
            : _hostWindow.IsActive && _hostWindow.IsVisible ? _hostWindow : null;

    public void Dispose()
    {
        _disposed = true;
        _queued.Clear();
        foreach (var conversationId in _questionToasts) _system.RemoveSystemToast(conversationId);
        _center.Published -= OnPublished;
        _center.Dismissed -= OnDismissed;
        _backgroundStreams.TaskCompleted -= OnStreamCompleted;
        _backgroundStreams.TaskFailed -= OnStreamFailed;
        _questions.PendingChanged -= OnQuestionPendingChanged;
        _approvals.PendingChanged -= OnQuestionPendingChanged;
        MolaWindow.AnyWindowActivated -= OnWindowActivated;
        _hostWindow.Closed -= OnHostWindowClosed;
    }
}
