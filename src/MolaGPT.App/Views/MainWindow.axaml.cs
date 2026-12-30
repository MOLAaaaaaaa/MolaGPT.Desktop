using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using Avalonia;
using Avalonia.Input.Platform;      // ClipboardExtensions.SetTextAsync
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using MolaGPT.App.Infrastructure;
using MolaGPT.App.Rendering;
using MolaGPT.App.Remote;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Models;
using MolaGPT.Desktop.Services;
using MolaGPT.Storage;
using MolaGPT.Presentation.Artifacts;
using MolaGPT.ViewModels;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.App.Views;

public partial class MainWindow : MolaWindow
{
    private readonly MainViewModel _main;
    private readonly ChatViewModel _chat;
    private readonly ConversationListViewModel _conversations;
    private readonly ComposerViewModel _composer;
    private readonly SettingsViewModel _settings;
    private readonly MemoryService _memory;
    private readonly UpdateCheckService _updateCheck;
    private readonly MolaGptAuthService _auth;
    private readonly CloudSyncService _cloudSync;
    private readonly ImageWorkbenchTasks _imageTasks;
    private readonly PythonRuntimeSetup _pythonSetup;
    private readonly AgentRuntimeSetup _agentRuntime;
    private readonly NotificationCenter _notifications;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Func<SettingsWindow> _createSettingsWindow;
    private readonly Func<LoginWindow> _createLoginWindow;
    private readonly RemoteWorkSettingsViewModel _remoteWork;
    private readonly SponsorsService _sponsors;
    private readonly MembershipService _membership;
    private readonly SlidesEditorService _slides;
    private readonly SlidesPageRenderer _slidesRenderer;
    private readonly Dictionary<string, SlidesEditorWindow> _slidesWindows = new(StringComparer.Ordinal);
    private readonly HashSet<string> _downloadingSlides = new(StringComparer.Ordinal);
    private bool _openingMembership;

    private bool _sidebarCollapsed;
    private bool _userCollapsedSidebar;
    private bool _autoCollapsedSidebar;
    private bool _userExpandedInNarrow;
    private SettingsWindow? _settingsWindow;
    private AboutWindow? _aboutWindow;
    private SupportWindow? _supportWindow;
    private ImageGenerationWorkbenchView? _imageWorkbench;
    internal string? DisplayedImageTaskId => _main.IsImageWorkbenchVisible ? _imageWorkbench?.ConversationId : null;
    private int _compactionTokensBeforeAtStart;
    private readonly Transitions _artifactPanelTransitions = new();
    private bool _artifactResizeActive;
    private Point _artifactResizeStart;
    private double _artifactResizeStartWidth;
    private double _drawerWidth = 406;

    /// <summary>Shared so that flipping sides twice in a row replaces the banner
    /// instead of stacking two.</summary>
    private const string ModeSwitchNotificationKey = "mode-switch";

    /// <summary>Progress on the way in, outcome on the way out, one key so the
    /// second replaces the first.</summary>
    private const string CompactionNotificationKey = "context-compaction";

    /// <summary>The in-app banner stack. <see cref="NotificationRouter"/> drives it.</summary>
    public NotificationHost Notifications => PART_Notifications;

    /// <summary>For controls built in code inside the transcript, which have no
    /// injection path of their own; they reach it through their TopLevel.</summary>
    internal NotificationCenter NotificationCenter => _notifications;

    internal MainWindow(
        MainViewModel main,
        ProviderRegistry providers,
        UpdateCheckService updateCheck,
        MolaGptAuthService auth,
        CloudSyncService cloudSync,
        AttachmentStore attachmentStore,
        ImageWorkbenchTasks imageTasks,
        PythonRuntimeSetup pythonSetup,
        AgentRuntimeSetup agentRuntime,
        NotificationCenter notifications,
        IHttpClientFactory httpClientFactory,
        Func<SettingsWindow> createSettingsWindow,
        Func<LoginWindow> createLoginWindow,
        RemoteWorkSettingsViewModel remoteWork,
        SponsorsService sponsors,
        MembershipService membership,
        SlidesEditorService slides,
        SlidesPageRenderer slidesRenderer,
        MemoryService memory)
    {
        _main = main;
        _main.CopyTextRequested += OnCopyTextRequested;
        _chat = main.Chat;
        _conversations = main.ConversationList;
        _composer = main.Composer;
        _settings = main.Settings;
        _updateCheck = updateCheck;
        _auth = auth;
        _cloudSync = cloudSync;
        _imageTasks = imageTasks;
        _notifications = notifications;
        _httpClientFactory = httpClientFactory;
        _sponsors = sponsors;
        _membership = membership;
        _slides = slides;
        _slidesRenderer = slidesRenderer;
        _memory = memory;
        _pythonSetup = pythonSetup;
        _agentRuntime = agentRuntime;
        _createSettingsWindow = createSettingsWindow;
        _createLoginWindow = createLoginWindow;
        _remoteWork = remoteWork;
        _composer.EnsureAgentRuntimeAsync = EnsureAgentRuntimeForSendAsync;
        _composer.RelocateProjectAsync = RelocateProjectAsync;

        InitializeComponent();
        PART_Sidebar.DataContext = _conversations;
        PART_Transcript.DataContext = _chat;
        PART_Transcript.AttachAttachmentStore(attachmentStore);
        PART_AgentStart.Attach(_main);
        PART_AgentStart.ImageRequested += OnImageRequested;
        PART_AgentStart.SessionPicked += OnAgentSessionPicked;
        PART_AgentStart.RolePicked += PART_Composer.PickPersona;
        PART_AgentStart.SlidesRequested += async () => await EnterSlidesModeAsync();
        PART_ProjectPath.Click += (_, _) => PART_Composer.ShowProjects(PART_ProjectPath);
        PART_Composer.Models.Attach(providers, _main);
        PART_Composer.Engines.EngineRequested += id =>
        {
            var agent = id is null ? null : providers.GetById(id) as ExternalAgentProvider;
            if (id is not null && agent?.Status.Availability != ExternalAgentAvailability.Ready)
            {
                OpenSettings(window => window.OpenExternalAgentsPage());
                return;
            }
            if (!_main.TrySelectWorkEngine(agent))
            {
                if (id is null && !_chat.IsConversationLoading) OpenProviderSettings();
                return;
            }
            PART_Composer.FocusInput();
        };
        void RefreshEngines() => PART_Composer.Engines.Refresh(_chat, providers);
        void ProvidersChanged(object? sender, EventArgs e) => RefreshEngines();
        providers.Changed += ProvidersChanged;
        Closed += (_, _) => providers.Changed -= ProvidersChanged;
        _chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ChatViewModel.ActiveProvider) or nameof(ChatViewModel.ConversationId))
                RefreshEngines();
            if (e.PropertyName == nameof(ChatViewModel.ConversationId))
                PART_ComposerOverlay.Offset = default;
        };
        RefreshEngines();
        PART_Composer.DataContext = _composer;
        PART_Composer.ProjectFolderRequested += OnProjectFolderRequested;
        PART_Composer.EditProjectRequested += OnEditProjectRequested;
        // The composer floats over the transcript; whatever height it has is kept
        // clear at the transcript's bottom.
        PART_ComposerOverlay.SizeChanged += (_, e) =>
        {
            var reserve = e.NewSize.Height + PART_ComposerOverlay.Margin.Bottom - ComposerOverTranscriptPadding;
            PART_Transcript.SetBottomReserve(reserve);
            PART_SlidesHome.SetBottomReserve(reserve);
        };
        DataContext = _main;
        ApplyFontScale(_settings.FontScale);
        StreamTailFade.Configure(_settings.StreamFadeEnabled);
        _settings.PropertyChanged += OnSettingsPropertyChanged;
        PART_TitleBar.SetSettingsNoticeVisible(_settings.HasSettingsNotice);
        PART_TitleBar.SetRemotePhoneConnected(_remoteWork.PhoneConnected);
        _remoteWork.PropertyChanged += OnRemoteWorkPropertyChanged;

        PART_Header.AttachMain(_main);
        PART_Header.RemoveWorktreeRequested += OnRemoveWorktree;
        PART_Header.ModelSelector.Click += (_, _) => PART_Composer.ShowModels(PART_Header.ModelSelector);
        PART_Transcript.Bind(TranscriptView.AllowMessageEditingProperty, new Avalonia.Data.Binding("CanEditHistory") { Source = _chat });
        PART_Transcript.Bind(TranscriptView.IsRoleChatProperty, new Avalonia.Data.Binding("IsRoleChat") { Source = _chat });
        PART_TitleBar.SettingsRequested += (_, _) => OpenSettings();
        PART_TitleBar.AboutRequested += (_, _) => OpenAbout();
        PART_TitleBar.ThemeToggleRequested += (_, _) => ToggleTheme();
        PART_TitleBar.LoginRequested += async (_, _) => await OpenAccountAsync();
        PART_TitleBar.AgentStatusRequested += (_, _) => OpenAgentSettings();

        PART_ArtifactCanvas.AskRequested += (_, image) =>
        {
            // A maximized canvas covers the composer the picture is going to.
            _main.ArtifactCanvasMaximized = false;
            PART_Composer.AttachImage(image.Png, image.FileName);
        };
        PART_Composer.PersonaSettingsRequested += (_, startNew) => OpenPersonaSettings(startNew);
        PART_Composer.ApprovalSettingsRequested += (_, _) => OpenApprovalSettings();
        PART_Composer.SearchSettingsRequested += (_, _) => OpenSearchSettings();
        PART_Composer.ProviderToolsRequested += (_, providerId) => OpenProviderToolsSettings(providerId);
        PART_Composer.PersonaSelectionFailed += (_, error) => _notifications.Error("角色切换失败", error, "persona-selection");
        _main.SystemPromptRequested = () => _ = OpenSystemPromptAsync();
        _main.ImageWorkbenchRequested = conversationId => OpenImageWorkbench(conversationId);

        // Width is animated on the compositor, so collapsing the sidebar stays
        // smooth even while a conversation is still materializing behind it.
        // The WPF version animated the Grid column instead, because a
        // ColumnDefinition is not a FrameworkElement and cannot carry a
        // storyboard; here the card itself is animatable.
        var slide = new Transitions
        {
            new DoubleTransition
            {
                Property = WidthProperty,
                Duration = TimeSpan.FromMilliseconds(200),
                Easing = new CubicEaseOut()
            }
        };
        PART_SidebarCard.Transitions = slide;
        PART_SidebarGap.Transitions = slide;

        // Same treatment for the artifact drawer. It used to appear and vanish
        // by IsVisible, which is the one thing a drawer must not do — the panel
        // it is standing in for slides.
        _artifactPanelTransitions.Add(new DoubleTransition
        {
            Property = WidthProperty,
            Duration = TimeSpan.FromMilliseconds(200),
            Easing = new CubicEaseOut()
        });
        PART_ArtifactCard.Transitions = _artifactPanelTransitions;
        PART_ArtifactGap.Transitions = _artifactPanelTransitions;
        _main.PropertyChanged += OnMainPropertyChanged;
        PART_SubagentScroll.ScrollChanged += OnSubagentScrollChanged;
        PART_SubagentScroll.PointerWheelChanged += (_, e) =>
        {
            if (e.Delta.Y > 0) _subagentFollowBottom = false;
        };
        SyncArtifactPanel();
        PART_BodyGrid.SizeChanged += OnArtifactLayoutSizeChanged;
        PART_SidebarCard.SizeChanged += OnArtifactLayoutSizeChanged;
        PART_SidebarGap.SizeChanged += OnArtifactLayoutSizeChanged;

        PART_Sidebar.CollapseRequested += (_, _) => SetSidebarCollapsed(true, isAutomatic: false);
        PART_Header.ExpandSidebarRequested += (_, _) => SetSidebarCollapsed(false, isAutomatic: false);
        PART_Header.NewConversationRequested += (_, _) => NewConversation();
        PART_Header.WorkbenchTabRequested += (_, showGallery) => _imageWorkbench?.SetGalleryVisible(showGallery);
        PART_Header.WorkbenchNewTaskRequested += (_, _) => _imageWorkbench?.StartNewTask();
        PART_Header.WorkbenchSettingsRequested += (_, _) => OpenProviderSettings();
        PART_Sidebar.NewConversationRequested += (_, _) => NewConversation();
        PART_Sidebar.AddProjectRequested += async (_, _) => await AddProjectAsync();
        PART_Sidebar.NewProjectConversationRequested += OnNewProjectConversationRequested;
        PART_Sidebar.EditProjectRequested += OnEditProjectRequested;
        PART_Sidebar.RemoveProjectRequested += OnRemoveProjectRequested;
        PART_Sidebar.NewImageTaskRequested += (_, _) => OnImageRequested();
        PART_TitleBar.ModeRequested += (_, mode) => SwitchMode(mode);

        // Picking a model from the other side of the Chat ↔ local-agent boundary
        // cannot continue the current thread, so the header asks for a fresh one.
        // Reported after the fact rather than warned about in the picker: written
        // on the picker's footer button, the consequence read as that button's.
        // Not raised for the title-bar segments — there the user watched the mode
        // move, and a banner restating it is noise.
        PART_Composer.Models.Picked += target =>
        {
            if (target is null) return;
            _notifications.Info(
                $"已切换到 {target}",
                "已为你新建一个对话",
                key: ModeSwitchNotificationKey);
        };
        PART_Transcript.QuoteRequested += (_, text) => _composer.SetQuote(text);
        PART_Transcript.RetryRequested += (_, message) =>
        {
            if (_composer.RetryCommand.CanExecute(message))
                _composer.RetryCommand.Execute(message);
        };
        PART_Transcript.EditRequested += async (_, message) =>
        {
            if (!_chat.CanEditHistory) return;
            var text = await new MessageEditorWindow().ShowForAsync(message.FullContent, this);
            if (text is not null)
            {
                try
                {
                    var edited = await _chat.EditMessageAsync(message, text);
                    if (edited?.Role == ChatMessage.RoleUser)
                        await _composer.ReplyToExistingUserAsync(edited);
                }
                catch (Exception ex) { _notifications.Error("消息保存失败", ex.Message, "message-edit"); }
            }
        };
        PART_Transcript.ContinueRequested += (_, message) =>
        {
            if (_composer.ContinueCommand.CanExecute(message)) _composer.ContinueCommand.Execute(message);
        };
        PART_Transcript.ForkRequested += async (_, message) =>
        {
            try
            {
                var branch = await _chat.CreateBranchAsync(message);
                if (branch?.Role == ChatMessage.RoleUser)
                    await _composer.ReplyToExistingUserAsync(branch);
            }
            catch (Exception ex) { _notifications.Error("无法建立分支", ex.Message, "conversation-fork"); }
        };
        PART_Transcript.BranchSelectionRequested += async (message, offset) =>
        {
            try { await _chat.SelectMessageBranchAsync(message, offset); }
            catch (Exception ex) { _notifications.Error("无法切换时间线", ex.Message, "conversation-branch"); }
        };
        PART_Transcript.BranchToConversationRequested += async (_, message) =>
        {
            try { await _main.BranchToNewConversationAsync(message); }
            catch (Exception ex) { _notifications.Error("无法建立分支", ex.Message, "conversation-fork"); }
        };
        PART_Transcript.StopTaskRequested += (_, taskId) => _chat.StopTask(taskId);
        PART_Transcript.OpenSlidesRequested += (_, row) => OpenSlidesEditor(row);
        PART_Transcript.DownloadSlidesRequested += async (_, row) => await DownloadSlidesFromCardAsync(row);
        PART_Composer.SlidesRequested += async (_, _) => await EnterSlidesModeAsync();
        PART_Composer.SlidesLibraryRequested += async (_, _) => await ShowSlidesLibraryAsync();
        PART_Sidebar.SlidesLibraryRequested += async (_, _) => await ShowSlidesLibraryAsync();
        WireSlidesHome();
        _auth.SessionChanged += OnAuthSessionChangedForSlides;

        PART_Transcript.ErrorActionRequested += async (_, message) =>
        {
            switch (message.ErrorAction)
            {
                case MessageErrorAction.SwitchModel:
                    PART_Composer.ShowModels(PART_Header.ModelSelector);
                    break;
                case MessageErrorAction.Retry:
                    if (_composer.RetryCommand.CanExecute(message)) await _composer.RetryAsync(message);
                    break;
                case MessageErrorAction.SignIn:
                    await OpenLoginAsync(this, force: true);
                    break;
                case MessageErrorAction.AccountSecurity:
                    await OpenAccountSecurityAsync();
                    break;
                case MessageErrorAction.ViewUsage:
                    await OpenAccountAsync();
                    break;
            }
        };
        TrackMessageActions();
        Activated += (_, _) =>
        {
            _ = _main.RefreshUsageAsync(force: true);
        };

        _chat.PropertyChanged += OnChatPropertyChanged;
        // The gauge instance outlives every conversation, so one subscription covers
        // all of them. Compaction is the one thing this app does that takes seconds,
        // rewrites the conversation, and — until now — happened entirely inside a
        // popup nobody has open at the time.
        _chat.ContextGauge.PropertyChanged += OnContextGaugePropertyChanged;
        _composer.Attachments.CollectionChanged += OnComposerAttachmentsChanged;
        SyncChrome();
        RefreshAccountState();
        ApplyAccountFeatureVisibility();

        PART_TitleBar.CloseRequested += (_, _) => Close();

        Activated += ShowAgentIntro;
        Opened += (_, _) =>
        {
            PART_Composer.FocusInput();
            _agentRuntime.OfferUpdateForIncompatibleInstall(OpenProviderSettings);
        };
        Closed += (_, _) =>
        {
            _settings.PropertyChanged -= OnSettingsPropertyChanged;
            _chat.PropertyChanged -= OnChatPropertyChanged;
            _remoteWork.PropertyChanged -= OnRemoteWorkPropertyChanged;
            _main.SystemPromptRequested = null;
            _main.ImageWorkbenchRequested = null;
            _composer.EnsureAgentRuntimeAsync = null;
            _composer.RelocateProjectAsync = null;
            _chat.ContextGauge.PropertyChanged -= OnContextGaugePropertyChanged;
            _main.PropertyChanged -= OnMainPropertyChanged;
            _main.CopyTextRequested -= OnCopyTextRequested;
            _composer.Attachments.CollectionChanged -= OnComposerAttachmentsChanged;
            _auth.SessionChanged -= OnAuthSessionChangedForSlides;
            CloseAllSlidesWindows();
        };
    }

    /// <summary>
    /// A spreadsheet, PDF or Office file just went into the composer and nothing
    /// can run code over its original. MolaGPT Chat opens files on the server, a
    /// persona that switched Python off has already decided, and without the agent
    /// runtime there is no local side for Python to serve yet.
    /// </summary>
    private void OnComposerAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || e.NewItems is null) return;
        if (_chat.ActiveProvider?.Kind == ProviderKind.MolaGptProxy) return;
        if (_chat.ActivePersona?.Profile.EnablePython == false) return;
        if (!_agentRuntime.IsCompatible) return;
        _pythonSetup.OfferForAttachments(e.NewItems.OfType<Attachment>());
    }

    /// <summary>Apply the account entry visibility preference.</summary>
    private void ApplyAccountFeatureVisibility()
    {
        var show = _settings.ShowAccountFeatures;
        PART_TitleBar.SetAccountFeaturesVisible(show);
        _conversations.ShowAccountConversations = show;
        _chat.AccountProvidersAllowed = show;
        _composer.RefreshSlidesEntryVisibility();
        if (!show) _main.LeaveHiddenAccountProviders();
    }

    /// <summary>
    /// Say out loud that the conversation is being summarized.
    ///
    /// Both kinds land here: the manual button and the automatic cut mid-answer. The
    /// automatic one is the reason this exists at all — it happens without anyone
    /// asking, takes a model call to finish, and until now the only sign of it was
    /// the answer appearing to stall.
    ///
    /// <see cref="ContextGaugeViewModel.ApplyCompaction"/> sets the outcome before it
    /// lowers the flag, so the finished branch below reads the result rather than the
    /// state the run started in.
    /// </summary>
    private void OnContextGaugePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ContextGaugeViewModel.IsCompacting)) return;

        var gauge = _chat.ContextGauge;
        if (gauge.IsCompacting)
        {
            // Remembered so the end can tell "this run cut something" from "this
            // conversation compacted at some point earlier": an aborted run leaves
            // the previous run's numbers standing, and reporting those as fresh
            // would announce a compaction that did not happen.
            _compactionTokensBeforeAtStart = gauge.LastCompactionTokensBefore;
            _notifications.Progress(CompactionNotificationKey, "正在压缩上下文");
            return;
        }

        if (gauge.HasCompactionError)
        {
            _notifications.Error("上下文压缩失败", gauge.CompactionError, CompactionNotificationKey);
            return;
        }

        if (gauge.HasCompacted && gauge.LastCompactionTokensBefore != _compactionTokensBeforeAtStart)
        {
            _notifications.Success("上下文已压缩", gauge.CompactedText, CompactionNotificationKey);
            return;
        }

        // Aborted, or the agent found nothing worth summarizing. A progress banner is
        // showing and nothing is going to replace it, so retract it rather than
        // leaving "正在压缩上下文" pinned to a run that already ended.
        _notifications.Dismiss(CompactionNotificationKey);
    }

    // Only the last answer can be retried or resumed. Outside a countdown
    // the next time-based change is the sidebar's local date rollover.
    private void TrackMessageActions()
    {
        var timer = new DispatcherTimer();
        MessageViewModel? latest = null;
        void Refresh(object? sender = null, EventArgs? e = null)
        {
            timer.Stop();
            if (!IsVisible || WindowState == WindowState.Minimized) return;
            _conversations.RefreshDate();
            var now = DateTimeOffset.Now;
            var delay = new DateTimeOffset(now.Date.AddDays(1)) - now;
            if (latest?.RequestError is { } error)
            {
                var remainingMs = error.RetryAt.GetValueOrDefault() - now.ToUnixTimeMilliseconds();
                var waiting = remainingMs > 0;
                latest.RefreshErrorAction(
                    !waiting && error.IsPausedWork && _composer.ContinueCommand.CanExecute(latest),
                    !waiting && _composer.RetryCommand.CanExecute(latest));
                // Only a visible countdown changes every second. Other actions
                // (e.g. a paused Work turn) just need to wake at their deadline.
                if (latest.ErrorAction == MessageErrorAction.Retry) remainingMs = Math.Min(remainingMs, 1000);
                if (waiting && remainingMs < delay.TotalMilliseconds) delay = TimeSpan.FromMilliseconds(remainingMs);
            }
            timer.Interval = delay;
            timer.Start();
        }
        void MessageChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(MessageViewModel.RequestError) or nameof(MessageViewModel.IsStreaming)
                or nameof(MessageViewModel.HasPreviousUser)) Refresh();
        }
        void ChatChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(ChatViewModel.LatestAssistant)) return;
            if (latest is not null) latest.PropertyChanged -= MessageChanged;
            latest = _chat.LatestAssistant;
            if (latest is not null) latest.PropertyChanged += MessageChanged;
            Refresh();
        }
        timer.Tick += Refresh;
        Activated += Refresh;
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty || e.Property == WindowStateProperty) Refresh();
        };
        _chat.PropertyChanged += ChatChanged;
        _composer.RetryCommand.CanExecuteChanged += Refresh;
        _composer.ContinueCommand.CanExecuteChanged += Refresh;
        ChatChanged(null, new PropertyChangedEventArgs(nameof(ChatViewModel.LatestAssistant)));
        Closed += (_, _) =>
        {
            timer.Stop();
            if (latest is not null) latest.PropertyChanged -= MessageChanged;
            _chat.PropertyChanged -= ChatChanged;
            _composer.RetryCommand.CanExecuteChanged -= Refresh;
            _composer.ContinueCommand.CanExecuteChanged -= Refresh;
        };
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.FontScale))
            ApplyFontScale(_settings.FontScale);
        if (e.PropertyName == nameof(SettingsViewModel.StreamFadeEnabled))
            StreamTailFade.Configure(_settings.StreamFadeEnabled);
        if (e.PropertyName == nameof(SettingsViewModel.ShowAccountFeatures))
            ApplyAccountFeatureVisibility();
        if (e.PropertyName == nameof(SettingsViewModel.HasSettingsNotice))
            PART_TitleBar.SetSettingsNoticeVisible(_settings.HasSettingsNotice);
        if (e.PropertyName == nameof(SettingsViewModel.AccountSessionGeneration))
            RefreshAccountState();
    }

    internal void ApplyFontScale(double value)
        => ApplyFontScale(PART_UiScale, value);

    internal static void ApplyFontScale(LayoutTransformControl host, double value)
    {
        var scale = SettingsViewModel.NormalizeFontScale(value);
        host.LayoutTransform = new ScaleTransform(scale, scale);
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChatViewModel.CurrentMode)
            or nameof(ChatViewModel.ActiveModel)
            or nameof(ChatViewModel.ActiveModelLabel)
            or nameof(ChatViewModel.ConversationTitle))
        {
            SyncChrome();
        }
    }

    private void SyncChrome()
    {
        Title = string.IsNullOrWhiteSpace(_chat.ConversationTitle)
            ? "MolaGPT"
            : _chat.ConversationTitle;

        // Work stays lit for BYOK: the account-vs-own-key split is chosen in the
        // model selector, not in the title bar.
        //
        // Neither is lit while the image workbench is up. Both segments say
        // 「…对话」 — they answer "where does this conversation run", and the
        // workbench is not a conversation. Lighting one used to just leak
        // whichever mode happened to be loaded behind it. Unlit, the pair reads
        // as what it now is: the way back to a conversation. SyncModeThumb
        // already handles the no-target case by hiding the capsule.
        var mode = _chat.CurrentMode;
        var inWorkbench = _main.IsImageWorkbenchVisible;
        PART_TitleBar.SetMode(
            !inWorkbench && mode == AppMode.Chat,
            !inWorkbench && mode is AppMode.Work or AppMode.Byok);
    }

    private async void OnAgentSessionPicked(ExternalAgentSession session)
    {
        try { await _main.ContinueAgentSessionAsync(session); }
        catch (Exception ex) { _notifications.Error("终端会话读取失败", ex.Message, "agent-session"); }
    }

    private void SetSidebarCollapsed(bool collapsed, bool isAutomatic = false)
    {
        if (!isAutomatic)
        {
            _userCollapsedSidebar = collapsed;
            if (collapsed)
            {
                _autoCollapsedSidebar = false;
                _userExpandedInNarrow = false;
            }
            else if (_autoCollapsedSidebar)
            {
                _autoCollapsedSidebar = false;
                _userExpandedInNarrow = true;
            }
        }
        else
        {
            _autoCollapsedSidebar = collapsed;
        }

        if (_sidebarCollapsed == collapsed) return;
        _sidebarCollapsed = collapsed;

        PART_SidebarCard.Width = collapsed ? 0 : 280;
        PART_SidebarGap.Width = collapsed ? 0 : 16;
        PART_Header.SetSidebarCollapsed(collapsed);
    }

    private const double ArtifactPanelGap = 16;
    private const double SidebarOccupiedWidth = 280 + 16;

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SelectedSubagent))
        {
            _subagentFollowBottom = _main.SelectedSubagent is { IsRunning: true, IsServer: false };
            PART_SubagentScroll.ScrollToHome();
            if (_subagentFollowBottom) QueueSubagentScrollToEnd();
        }

        if (e.PropertyName is nameof(MainViewModel.ArtifactPanelVisible)
            or nameof(MainViewModel.SubagentPanelSelected)
            or nameof(MainViewModel.IsArtifactPanelAvailable)
            or nameof(MainViewModel.ArtifactCanvasVisible)
            or nameof(MainViewModel.ArtifactCanvasMaximized))
        {
            SyncArtifactPanel();
        }

        // The mode segments read this flag, and entering or leaving the
        // workbench does not touch ChatViewModel — so without this the capsule
        // would only catch up on the next unrelated chat change.
        if (e.PropertyName is nameof(MainViewModel.IsImageWorkbenchVisible))
        {
            if (_main.IsImageWorkbenchVisible)
            {
                PageEntranceMotion.Play(PART_ImageWorkbenchHost);
            }
            else
            {
                _imageWorkbench?.Suspend();
                PageEntranceMotion.Play(PART_SlidesHome.IsVisible ? (Visual)PART_SlidesHome : PART_Transcript);
            }
            SyncChrome();
        }
    }

    /// <summary>
    /// Drives the drawer off its two view-model flags. Width rather than
    /// IsVisible, so the transition above has something to animate — and the
    /// availability flag closes it outright, because a panel that slid shut but
    /// left its 16px gutter behind is just a gap nobody can explain.
    /// </summary>
    private void SyncArtifactPanel()
    {
        var open = _main.ArtifactPanelVisible && _main.IsArtifactPanelAvailable;
        var canvas = open && _main.IsArtifactPreviewVisible;
        var maximized = canvas && _main.ArtifactCanvasMaximized;
        PART_ResizeGrip.IsVisible = open && !maximized;
        PART_Transcript.SetDrawerHandlesVisible(_main.IsArtifactHandleVisible && (_chat.HasArtifacts || _chat.HasNativeSubagents));

        if (!open) _userExpandedInNarrow = false;
        ApplyResponsiveSidebarCollapse(open, maximized);

        PART_MainCard.IsVisible = !maximized;
        Grid.SetColumn(PART_ArtifactCard, maximized ? 2 : 4);
        Grid.SetColumnSpan(PART_ArtifactCard, maximized ? 3 : 1);
        PART_ArtifactCard.HorizontalAlignment = maximized
            ? Avalonia.Layout.HorizontalAlignment.Stretch
            : Avalonia.Layout.HorizontalAlignment.Left;

        double width;
        if (maximized)
        {
            PART_ArtifactCard.Transitions = null;
            PART_ArtifactCard.MaxWidth = double.PositiveInfinity;
            PART_ArtifactCard.Width = double.NaN;
            PART_ArtifactGap.Width = 0;
            width = PART_BodyGrid.Bounds.Width;
        }
        else
        {
            PART_ArtifactCard.Transitions = _artifactResizeActive ? null : _artifactPanelTransitions;
            width = open ? ClampArtifactCanvasWidth(_drawerWidth) : 0;
            // Apply the shrink limit immediately, even while Width is animating.
            PART_ArtifactCard.MaxWidth = open ? width : double.PositiveInfinity;
            PART_ArtifactCard.Width = width;
            PART_ArtifactGap.Width = open ? ArtifactPanelGap : 0;
        }

        // The canvas hosts a native web view, and a native window paints over
        // everything Avalonia draws in its rectangle — banners included. Keep
        // them to the left of it while it is open.
        PART_NotificationPresenter.Margin = canvas && !maximized
            ? new Thickness(0, 58, 16 + width + ArtifactPanelGap + 14, 0)
            : NotificationsMargin;
    }

    private static readonly Thickness NotificationsMargin = new(0, 58, 30, 0);

    /// <summary>How far the composer may reach into the transcript's 24px bottom
    /// padding: the gap between the last row and the composer that the layout has
    /// always had.</summary>
    private const double ComposerOverTranscriptPadding = 16;

    private double ClampArtifactCanvasWidth(double width)
    {
        var sidebar = _sidebarCollapsed ? 0 : SidebarOccupiedWidth;
        var available = Math.Max(0, PART_BodyGrid.Bounds.Width - sidebar - ArtifactPanelGap);
        var maximum = Math.Max(0, Math.Min(available * 0.62, available - MinChatWidth));
        return Math.Clamp(width, Math.Min(MinCanvasWidth, maximum), maximum);
    }

    private const double MinCanvasWidth = 360;
    private const double MinChatWidth = 420;

    private void ApplyResponsiveSidebarCollapse(bool panelOpen, bool maximized)
    {
        var bodyWidth = PART_BodyGrid.Bounds.Width;
        if (bodyWidth <= 0) return;

        var rightWidth = MinCanvasWidth + ArtifactPanelGap;
        var needsCollapse = panelOpen && !maximized && (bodyWidth - SidebarOccupiedWidth - rightWidth) < MinChatWidth;

        if (needsCollapse)
        {
            if (!_sidebarCollapsed && !_userExpandedInNarrow)
                SetSidebarCollapsed(true, isAutomatic: true);
        }
        else if (_autoCollapsedSidebar && !_userCollapsedSidebar)
        {
            SetSidebarCollapsed(false, isAutomatic: true);
        }
    }

    private void OnArtifactLayoutSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if ((_main.ArtifactPanelVisible && _main.IsArtifactPanelAvailable) || _autoCollapsedSidebar)
            SyncArtifactPanel();
    }

    private void OnArtifactResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (!PART_ResizeGrip.IsVisible || _main.ArtifactCanvasMaximized) return;
        _artifactResizeActive = true;
        _artifactResizeStart = e.GetPosition(PART_BodyGrid);
        _artifactResizeStartWidth = PART_ArtifactCard.Bounds.Width;
        // The width transition would chase the pointer 200 ms behind it.
        PART_ArtifactCard.Transitions = null;
        PART_ArtifactGap.Transitions = null;
        e.Pointer.Capture(PART_ArtifactGap);
        e.Handled = true;
    }

    private void OnArtifactResizeMoved(object? sender, PointerEventArgs e)
    {
        if (!_artifactResizeActive) return;
        var position = e.GetPosition(PART_BodyGrid);
        _drawerWidth = ClampArtifactCanvasWidth(_artifactResizeStartWidth + _artifactResizeStart.X - position.X);
        SyncArtifactPanel();
        e.Handled = true;
    }

    private void OnArtifactResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_artifactResizeActive) return;
        _artifactResizeActive = false;
        e.Pointer.Capture(null);
        PART_ArtifactCard.Transitions = _artifactPanelTransitions;
        PART_ArtifactGap.Transitions = _artifactPanelTransitions;
        e.Handled = true;
    }

    private async void OnCopyTextRequested(object? sender, string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null) await clipboard.SetTextAsync(text);
        }
        catch
        {
            // Clipboard held by another process; nothing useful to report.
        }
    }

    private int _modeRequest;

    private async void SwitchMode(string mode)
    {
        var request = ++_modeRequest;
        var target = mode == "chat" ? AppMode.Chat : AppMode.Work;
        if (target == AppMode.Chat && _chat.IsStartupChatPending) return;
        if (_main.TrySwitchMode(target)) return;

        if (target == AppMode.Work)
        {
            var conversationId = _chat.ConversationId;
            var inWorkbench = _main.IsImageWorkbenchVisible;
            var ready = await _agentRuntime.EnsureUsableAsync();
            if (request != _modeRequest || conversationId != _chat.ConversationId
                || inWorkbench != _main.IsImageWorkbenchVisible)
                return;
            if (!ready)
            {
                _agentRuntime.OfferInstall(OpenProviderSettings);
                return;
            }
            if (!_main.TrySwitchMode(target)) OpenProviderSettings();
            return;
        }

        if (_settings.IsLoggedIn)
        {
            OpenSettings();
            return;
        }
        if (await OpenLoginAsync(this) && request == _modeRequest)
            _main.TrySwitchMode(target);
    }

    private void OnRemoteWorkPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RemoteWorkSettingsViewModel.PhoneConnected))
            PART_TitleBar.SetRemotePhoneConnected(_remoteWork.PhoneConnected);
    }

    private async Task<bool> EnsureAgentRuntimeForSendAsync()
    {
        if (!await _agentRuntime.EnsureUsableAsync())
        {
            _agentRuntime.OfferInstall(OpenProviderSettings);
            return false;
        }
        if (_chat.ActiveProvider is not null && _chat.ActiveModel is not null) return true;

        // The runtime is there and still nothing to send with: no model service.
        // Plain OpenSettings would land on the account page, which is the one page
        // that cannot help a signed-out user here.
        OpenProviderSettings();
        return false;
    }

    /// <summary>The title bar's account button: sign in, or — once signed in —
    /// the MolaGPT 账号 page, which holds usage alongside the account's
    /// settings.</summary>
    private async void OnAccountSecurityClick(object? sender, Avalonia.Interactivity.RoutedEventArgs args) =>
        await OpenAccountSecurityAsync();

    private async Task OpenAccountSecurityAsync()
    {
        try { CommunityLinks.TryOpenBrowser(await _auth.CreateAccountSecurityLinkAsync()); }
        catch (Exception) { _notifications.Error("暂时无法打开账户安全", "请稍后重试。", "account-security"); }
    }

    private async Task OpenAccountAsync()
    {
        if (string.IsNullOrEmpty(_auth.CurrentJwt))
        {
            await OpenLoginAsync(this);
            return;
        }

        OpenSettings(window => window.OpenAccountPage());
    }

    internal async Task<bool> OpenLoginAsync(Window owner, bool force = false)
    {
        if (!force && !string.IsNullOrEmpty(_auth.CurrentJwt)) return true;

        var login = _createLoginWindow();
        var success = await login.ShowDialog<bool>(owner);
        if (success) CompleteAccountLogin();
        return success;
    }

    internal void CompleteAccountLogin()
    {
        if (!_auth.ReadSession().IsLoggedIn) return;

        _ = _main.RefreshUsageAsync(force: true);
        _ = SyncAfterLoginAsync();
    }

    internal async Task OpenMembershipAsync(Window owner, string? productKey = null)
    {
        if (_openingMembership) return;
        _openingMembership = true;
        try
        {
            if (!await OpenLoginAsync(owner)) return;
            var url = await _membership.CreatePortalAsync(productKey);
            if (!CommunityLinks.TryOpenBrowser(url.AbsoluteUri))
                throw new InvalidOperationException("无法打开浏览器，请检查默认浏览器设置。");
        }
        catch (OperationCanceledException) when (string.IsNullOrEmpty(_auth.CurrentJwt)) { }
        catch (Exception ex)
        {
            _notifications.Error("无法打开支持页面", ex.Message, key: "membership");
        }
        finally
        {
            _openingMembership = false;
        }
    }

    private async Task SyncAfterLoginAsync()
    {
        try
        {
            await _cloudSync.RequestForegroundSyncAsync();
            await _conversations.ReloadAsync();
        }
        catch
        {
            // CloudSyncService publishes the user-facing failure state.
        }
    }

    private void RefreshAccountState() =>
        PART_TitleBar.SetAccountState(_settings.IsLoggedIn, _settings.MolaGptUsername);

    private void ToggleTheme()
    {
        _settings.ThemeMode = Application.Current?.ActualThemeVariant == ThemeVariant.Dark
            ? ThemeMode.Light
            : ThemeMode.Dark;
    }

    /// <summary>
    /// Opens settings, reusing the window if it is already up. A second copy
    /// would show the same view model through two sets of controls, and the one
    /// the user is not looking at would be the one holding stale text.
    /// </summary>
    internal void OpenSettings() => OpenSettings(null);

    private void OpenPersonaSettings(bool startNew) =>
        OpenSettings(window => window.OpenPersonaPage(startNew, _chat.ActivePersonaId));

    private void OpenApprovalSettings() => OpenSettings(window => window.OpenApprovalPage());

    internal void OpenProviderSettings() => OpenSettings(window => window.OpenProvidersPage());

    private void OpenSearchSettings() => OpenSettings(window => window.OpenSearchPage());

    internal void OpenVoiceSettings() => OpenSettings(window => window.OpenVoicePage());

    private void OpenProviderToolsSettings(string? providerId) =>
        OpenSettings(window => window.OpenProviderTools(providerId));

    private async Task OpenSystemPromptAsync()
    {
        if (!_chat.CanEditHistory) return;
        using var http = _httpClientFactory.CreateClient(HttpClientNames.Byok);
        var client = new MolaGPT.Core.Chat.OneShotCompletionClient(http);
        await new ConversationRoleWindow().ShowForAsync(_chat, client, _notifications, this);
        PART_Header.RefreshSecondaryUi();
    }

    private void OnImageRequested()
    {
        if (_chat.IsWork || _main.IsImageWorkbenchVisible)
        {
            _main.OpenImageWorkbenchTask();
            return;
        }

        _composer.ToggleImageGenerationMode();
        PART_Composer.FocusInput();
    }

    private void OpenImageWorkbench(string? conversationId)
    {
        if (_imageWorkbench is { } existing)
        {
            existing.Present(conversationId);
            PART_Header.UpdateWorkbenchHeader(existing.GetHeaderState());
            PART_Header.RefreshSecondaryUi();
            return;
        }

        var workbench = new ImageGenerationWorkbenchView(_settings, _imageTasks, conversationId, _notifications);
        // Through the sidebar rather than straight to OpenImageWorkbench: the
        // list has to end up highlighting the task the workbench switched to,
        // and SelectById is the one path that does both.
        workbench.OpenTaskRequested += (_, id) => _conversations.SelectById(id);
        workbench.OpenSettingsRequested += (_, _) => OpenProviderSettings();
        workbench.HeaderStateChanged += state => PART_Header.UpdateWorkbenchHeader(state);
        _imageWorkbench = workbench;
        PART_ImageWorkbenchHost.Content = workbench;
        workbench.Present(conversationId);
        PART_Header.UpdateWorkbenchHeader(workbench.GetHeaderState());
        PART_Header.RefreshSecondaryUi();
    }

    private void ShowAgentIntro(object? sender, EventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            if (!IsActive || !IsVisible || WindowState == WindowState.Minimized) return;
            Activated -= ShowAgentIntro;
            if (_remoteWork.TryClaimHint() && await new AgentAccessWindow().ShowDialog<bool>(this))
                OpenSettings(window => window.OpenExternalAgentsPage());
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    internal bool UseExternalAgent(ExternalAgentItemViewModel item) =>
        item.IsReady && !_chat.IsConversationLoading && _main.TrySwitchMode(AppMode.Work) && _main.TrySelectWorkEngine(item.Agent);

    internal void OpenAgentSettings() => OpenSettings(window => window.OpenAgentPage());

    internal void OpenBrowserSettings() => OpenSettings(window => window.OpenBrowserPage());

    internal void ContinueSelection(Selection.SelectionHandoff handoff)
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _composer.ExitSlidesMode();
        _main.ContinueSelection(handoff.Source, handoff.ProviderId, handoff.ModelId, handoff.Messages, handoff.Draft);
        PART_Composer.FocusInput();
    }

    internal void OpenSelectionSettings()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        OpenSettings(window => window.OpenSelectionPage());
    }

    private void OpenSettings(Action<SettingsWindow>? navigate)
    {
        if (_settingsWindow is { } existing)
        {
            var wasHidden = !existing.IsVisible;
            if (wasHidden) existing.PrepareReopen(refreshCurrentPage: navigate is null);
            navigate?.Invoke(existing);
            if (wasHidden) existing.Show(this);
            existing.Activate();
            return;
        }

        var window = _createSettingsWindow();
        window.KeepAliveOnClose = true;
        window.AccountRequested += async (_, _) => await OpenLoginAsync(window);
        window.SupportRequested += async (_, _) => await OpenMembershipAsync(window);
        window.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow = window;
        navigate?.Invoke(window);
        window.Show(this);
    }

    internal void TrimCachedViewsForBackground()
    {
        if (_settingsWindow is { IsVisible: false } cachedSettings)
            cachedSettings.ReleaseCachedWindow();

        if (!_main.IsImageWorkbenchVisible && _imageWorkbench is { HasDraft: false })
        {
            PART_ImageWorkbenchHost.Content = null;
            _imageWorkbench = null;
        }
    }

    internal void ReleaseCachedViewsForShutdown()
    {
        if (_settingsWindow is { } cachedSettings)
            cachedSettings.ReleaseCachedWindow();
    }

    internal void OpenAbout(bool checkUpdate = false)
    {
        if (_aboutWindow is { } existing)
        {
            existing.Activate();
        }
        else
        {
            _aboutWindow = new AboutWindow(_updateCheck, _settings);
            _aboutWindow.SupportRequested += (_, _) => OpenSupport(_aboutWindow);
            _aboutWindow.Closed += (_, _) => _aboutWindow = null;
            _aboutWindow.Show(this);
        }
        if (checkUpdate) _aboutWindow.CheckUpdate();
    }

    internal void OpenSupport(Window? owner = null)
    {
        if (_supportWindow is { } existing)
        {
            existing.Activate();
            return;
        }

        _supportWindow = new SupportWindow(_sponsors, _membership, _settings, OpenMembershipAsync);
        _supportWindow.Closed += (_, _) => _supportWindow = null;
        _supportWindow.Show(owner is { IsVisible: true } ? owner : this);
    }

    private void NewConversation()
    {
        _composer.ExitSlidesMode();
        _main.NewConversationCommand.Execute(null);
        PART_Composer.FocusInput();
    }

    private void OnAuthSessionChangedForSlides(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_slidesModeAccount != _auth.CurrentUsername) _composer.ExitSlidesMode();
            if (_slidesWorkspaceAccount != _auth.CurrentUsername || string.IsNullOrEmpty(_auth.CurrentJwt))
                _slidesWorkspaceWindow?.Close();
            _slidesHomeAccess = null;
            UpdateSlidesHomeVisibility();
            foreach (var editor in _slidesWindows.Values.ToArray())
                if (!editor.BelongsTo(_auth.CurrentUsername) || string.IsNullOrEmpty(_auth.CurrentJwt)) editor.ForceClose();
        });
    }

    private void CloseAllSlidesWindows()
    {
        foreach (var editor in _slidesWindows.Values.ToArray())
            editor.ForceClose();
        _slidesWindows.Clear();
    }

    private void OpenSlidesEditor(SlidesCardRow row) =>
        OpenSlidesEditor(row.SlidesId, row.Title, row.Revision, _chat.ConversationId);

    private void OpenSlidesEditor(string id, string? title, int? revision, string? conversation)
    {
        if (_slidesWindows.TryGetValue(id, out var existing))
        {
            if (!existing.EditorClosed && existing.BelongsTo(_auth.CurrentUsername))
            {
                existing.BringToFront();
                return;
            }
            existing.ForceClose();
        }
        if (string.IsNullOrEmpty(_auth.CurrentJwt))
        {
            _notifications.Warning("请先登录 MolaGPT", "登录后即可查看和编辑演示文稿。", "slides-auth");
            return;
        }
        DiagnosticLog.Write("slides", $"editor_open presentation={id} revision={revision}");
        var editor = new SlidesEditorWindow(
            id,
            conversation,
            title,
            _slides,
            _slidesRenderer,
            _notifications,
            StartSlidesAiEditAsync,
            _composer.ObserveCompletedServerRun,
            FocusSlidesConversationAsync);
        editor.Closed += async (_, _) =>
        {
            // Keep a closing writer reachable so reopening can cancel it before reading the draft.
            await editor.CloseSync;
            if (_slidesWindows.TryGetValue(id, out var current) && ReferenceEquals(editor, current))
                _slidesWindows.Remove(id);
        };
        _slidesWindows[id] = editor;
        editor.ShowNear(this);
    }

    private async Task<(string RunId, Task<string?> Failure)> StartSlidesAiEditAsync(string conversationId, string text)
    {
        if (!string.Equals(_chat.ConversationId, conversationId, StringComparison.Ordinal)
            || _main.IsImageWorkbenchVisible)
        {
            var switched = await _main.OpenConversationAsync(conversationId);
            if (!switched)
                throw new InvalidOperationException("找不到该演示文稿所属的原对话，请先同步对话列表后再试");
        }
        var account = _slides.Account;
        var access = await _slides.GetAccessAsync(CancellationToken.None);
        if (account != _slides.Account || _chat.ConversationId != conversationId)
            throw new InvalidOperationException("账户或对话已切换，请重新打开演示文稿");
        if (!access.CanCreate || _chat.ActiveProvider is not { Kind: ProviderKind.MolaGptProxy } provider)
            throw new InvalidOperationException("当前账户暂未开放演示文稿 AI 修改");
        var models = provider.Models.Where(model => access.Models.Contains(model.MolaGptModelKey)).ToArray();
        var selected = models.FirstOrDefault(model => model.Id == _chat.ActiveModel?.Id)
            ?? models.FirstOrDefault(model => model.MolaGptModelKey == access.PreferredModel) ?? models.FirstOrDefault()
            ?? throw new InvalidOperationException("演示文稿修改模型暂不可用");
        ApplySlidesModel(provider, selected);
        return await _composer.StartDirectPromptAsync(text);
    }

    private async Task FocusSlidesConversationAsync(string? conversationId)
    {
        if (!string.IsNullOrWhiteSpace(conversationId)
            && (!string.Equals(_chat.ConversationId, conversationId, StringComparison.Ordinal)
                || _main.IsImageWorkbenchVisible))
        {
            await _main.OpenConversationAsync(conversationId);
        }
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private async Task DownloadSlidesFromCardAsync(SlidesCardRow row)
    {
        if (string.IsNullOrEmpty(_auth.CurrentJwt))
        {
            _notifications.Warning("请先登录 MolaGPT", "登录后即可下载演示文稿。", "slides-auth");
            return;
        }
        if (!_downloadingSlides.Add(row.SlidesId)) return;

        var key = "slides-download-" + row.SlidesId;
        try
        {
            if (_slidesWindows.TryGetValue(row.SlidesId, out var openEditor) && !openEditor.EditorClosed && openEditor.BelongsTo(_auth.CurrentUsername))
                await openEditor.EnsureSynced();
            else
            {
                var draft = SlidesDocument.DraftFor(_slides, row.SlidesId);
                if (draft.Read() && draft.Dirty)
                {
                    OpenSlidesEditor(row);
                    await _slidesWindows[row.SlidesId].EnsureSynced();
                }
            }
            var suggestedName = SlidesEditorService.SanitizeFileName(row.Title) + ".pptx";
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "保存演示文稿",
                SuggestedFileName = suggestedName,
                DefaultExtension = "pptx",
                FileTypeChoices = [new FilePickerFileType("PowerPoint 演示文稿") { Patterns = ["*.pptx"] }],
            });
            if (file is null) return;

            var fileName = Path.GetFileName(file.Name);
            _notifications.Progress(key, "正在导出演示文稿", fileName);
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var progress = new Progress<double?>(ratio =>
            {
                if (ratio is { } value)
                    _notifications.Progress(key, "正在导出演示文稿", fileName, value);
            });

            await using (var destination = await file.OpenWriteAsync())
                await _slides.DownloadToStreamAsync(row.SlidesId, revision: null, destination, progress, cts.Token);

            var localPath = file.TryGetLocalPath();
            _notifications.Notify(new AppNotification
            {
                Key = key,
                Kind = NotifyKind.Success,
                Title = "已保存演示文稿",
                Body = fileName,
                ActionText = SlidesEditorWindow.CanOpenSavedPresentation(localPath) ? "打开 PPTX" : null,
                Action = SlidesEditorWindow.CanOpenSavedPresentation(localPath)
                    ? () => SlidesEditorWindow.OpenSavedPresentation(localPath!, _notifications) : null,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFailure("slides", $"card_export presentation={row.SlidesId} revision={row.Revision}", ex);
            _notifications.Error("演示文稿导出失败", ex.Message, key);
        }
        finally
        {
            _downloadingSlides.Remove(row.SlidesId);
        }
    }

    private void OnDrawerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !_main.ArtifactPanelVisible) return;
        if (_main.IsArtifactPreviewVisible) _main.ShowArtifactListCommand.Execute(null);
        else if (_main.SubagentsOpen && _chat.InspectingDispatch) _chat.InspectDispatch(null);
        else if (_main.IsSubagentDetailVisible) _main.ShowSubagentListCommand.Execute(null);
        else _main.ToggleArtifactPanelCommand.Execute(null);
        e.Handled = true;
    }

    private async void OnSaveArtifact(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_main.SelectedArtifact is not { IsComplete: true } item) return;
        var text = item.Content;
        var source = item.FullPath;
        if (source is null && text is null) return;
        try
        {
            var name = Path.GetFileName(item.FileName);
            if (source is null)
            {
                var extension = item.RenderKind switch
                {
                    ArtifactRenderKind.Html => ".html", ArtifactRenderKind.Svg => ".svg",
                    ArtifactRenderKind.Mermaid => ".mmd", ArtifactRenderKind.Table => ".csv",
                    ArtifactRenderKind.Markdown => ".md", _ => ".txt"
                };
                var invalid = Path.GetInvalidFileNameChars();
                var title = new string(item.FileName.Take(100).Select(c => invalid.Contains(c) ? '_' : c).ToArray());
                name = item.DeclaredName is null ? title + extension : Path.ChangeExtension(title, extension);
            }
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "交付物另存为", SuggestedFileName = name,
                DefaultExtension = Path.GetExtension(name).TrimStart('.'),
                FileTypeChoices = [FilePickerFileTypes.All], ShowOverwritePrompt = true
            });
            if (file is null) return;
            if (file.TryGetLocalPath() is not { } destination)
                throw new IOException("请选择本地保存位置。");
            if (source is not null)
            {
                if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase)) return;
                await Task.Run(() => File.Copy(source, destination, overwrite: true));
            }
            else await File.WriteAllTextAsync(destination, text!);
        }
        catch (Exception ex)
        {
            _notifications.Error("交付物保存失败", ex.Message, "artifact-save");
        }
    }

    private void OnArtifactClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Control { Tag: ArtifactItemViewModel artifact }
            && _main.OpenArtifactInCanvasCommand.CanExecute(artifact))
        {
            _main.OpenArtifactInCanvasCommand.Execute(artifact);
        }
    }

    private void OnArtifactMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout menu) return;
        var artifact = menu.Target?.DataContext as ArtifactItemViewModel
                       ?? menu.Target?.Tag as ArtifactItemViewModel;
        var actions = menu.Items.OfType<MenuItem>().ToArray();
        if (actions.Length != 2) return;
        actions[0].Tag = artifact;
        actions[1].Tag = artifact;
        actions[1].IsEnabled = artifact?.CanReveal == true;
    }

    private void OnArtifactMenuOpen(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: ArtifactItemViewModel artifact }
            && _main.OpenArtifactInCanvasCommand.CanExecute(artifact))
            _main.OpenArtifactInCanvasCommand.Execute(artifact);
    }

    private void OnArtifactMenuOpenFolder(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: ArtifactItemViewModel artifact }
            && _main.RevealArtifactCommand.CanExecute(artifact))
            _main.RevealArtifactCommand.Execute(artifact);
    }

    private bool _subagentFollowBottom = true;
    private bool _subagentScrollQueued;

    internal void OnDispatchHover(object? sender, PointerEventArgs e)
    {
        if (sender is not Control source) return;
        var id = source is Border { DataContext: Storage.Repositories.DispatchCard card } ? card.Id : source.Tag as string;
        if (id is null) return;
        var active = e.RoutedEvent == PointerEnteredEvent;
        var root = source is Button ? (Control)PART_ArtifactCard : PART_Transcript;
        foreach (var control in root.GetVisualDescendants().OfType<Control>())
        {
            if (control.Classes.Contains("dispatchcard") && control.DataContext is Storage.Repositories.DispatchCard row && row.Id == id
                || control.Classes.Contains("dispatchnode") && Equals(control.Tag, id))
                control.Classes.Set("linked", active);
        }
    }

    private void OnDispatchFilter(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { Tag: string index }) _chat.DispatchFilter = int.Parse(index);
    }

    private async void OnDispatchAction(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action } button || _chat.ConversationId is not { } parent) return;
        var row = button.DataContext as Storage.Repositories.DispatchCard;
        if (action == "stopAll")
        {
            if (await Confirm.AskAsync(this, "停止全部任务？", "已完成的改动会保留，停止的任务不再回报。", "全部停止")
                && parent == _chat.ConversationId) _composer.StopChildrenCommand.Execute(null);
            return;
        }
        if (action == "back") { _chat.InspectDispatch(null); return; }
        if (row is null && action != "tidy") return;
        if (action == "approval") { _composer.Approvals.SelectSource(row!.ChildId); return; }
        if (action == "inspect")
        {
            if (row!.WaitReason == "question") await _main.OpenConversationAsync(row.ChildId);
            else _chat.InspectDispatch(row.Id);
            return;
        }
        if (action == "retry" && row!.Report == "deferred")
        {
            if (!await Confirm.AskAsync(this, "继续回报？", "将在主对话发送「继续回报」，并可能开始新一轮回答。", "发送并继续")
                || _chat.ConversationId != parent) return;
            try { await _composer.ContinueReportsAsync(parent, row.Id); }
            catch (InvalidOperationException ex) { _notifications.Error("无法继续回报", ex.Message, "dispatch-action"); }
            return;
        }
        if (action == "stop" && !await Confirm.AskAsync(this, row!.StopLabel + "？", row.Title, row.StopLabel)) return;
        if (action == "open") { await _main.OpenConversationAsync(row!.ChildId); return; }
        if (action == "resume" && !await Confirm.AskAsync(this, "继续中断的任务？", $"将在「{row!.Title}」中重新发送原任务。请先确认已有改动，避免重复执行。", "继续任务")) return;
        if (action == "retry" && !await Confirm.AskAsync(this, "重新回报？", "主对话将再次收到任务状态，可能开始新一轮回答。", "重新回报")) return;
        if (_chat.ConversationId != parent) return;
        try
        {
            if (!_composer.ManageDispatch(parent, row?.Id ?? "", action)) _notifications.Info("任务状态已更新", "请查看当前任务列表。", "dispatch-action");
        }
        catch (InvalidOperationException ex) { _notifications.Error("无法操作任务", ex.Message, "dispatch-action"); }
    }

    private void OnSubagentClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Control { Tag: SubagentViewModel agent }) return;
        _main.OpenSubagent(agent);
    }

    private void OnSubagentScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.OffsetDelta.Y < -0.5)
            _subagentFollowBottom = false;
        if (e.OffsetDelta.Y > 0 && PART_SubagentScroll.Offset.Y >= PART_SubagentScroll.Extent.Height
            - PART_SubagentScroll.Viewport.Height - 24)
            _subagentFollowBottom = true;
        if (_subagentFollowBottom && e.ExtentDelta.Y > 0.5)
            QueueSubagentScrollToEnd();
    }

    private void QueueSubagentScrollToEnd()
    {
        if (_subagentScrollQueued) return;
        _subagentScrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _subagentScrollQueued = false;
            if (_subagentFollowBottom && _main.SelectedSubagent?.IsRunning == true) PART_SubagentScroll.ScrollToEnd();
        });
    }
}
