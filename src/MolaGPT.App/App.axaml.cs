using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.OpenGL;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using MolaGPT.App.Infrastructure;
using MolaGPT.App.Rendering;
using MolaGPT.App.Rendering.Canvas;
using MolaGPT.App.Remote;
using MolaGPT.App.Views;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Agents.Pi;
using MolaGPT.Core.Chat.LocalTools;
using MolaGPT.Core.Chat.Providers;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Chat.Tools.Browser;
using MolaGPT.Core.Chat.Tools.ComputerUse;
using MolaGPT.Core.Chat.Tools.Mcp;
using MolaGPT.Core.Chat.Tools.PythonExecution;
using MolaGPT.Core.Models;
using MolaGPT.Core.Net;
using MolaGPT.Core.Runtime;
using MolaGPT.Core.Voice;
using MolaGPT.Desktop.Services;
using MolaGPT.Storage;
using MolaGPT.Storage.Repositories;
using MolaGPT.ViewModels;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.App;

public partial class App : Application
{
    private sealed record PrewarmedStartup(
        ServiceProvider Services,
        ProviderRestoreSummary RestoredProviders,
        Dictionary<string, string?> SavedExternalAgentModels);

    private static Task<PrewarmedStartup>? _prewarmedStartup;
    private ServiceProvider? _services;

    internal static void StartBackgroundPrewarm()
    {
        if (_prewarmedStartup is not null) return;
        _prewarmedStartup = Task.Run(BuildStartupBundle);
    }

    private static PrewarmedStartup BuildStartupBundle()
    {
        var started = Stopwatch.GetTimestamp();
        var services = AppServices.Build();
        services.GetRequiredService<MolaGptDatabase>().EnsureSchema();
        var schemaReady = Stopwatch.GetTimestamp();
        services.GetRequiredService<SettingsRepository>().Preload();
        services.GetRequiredService<CredentialStore>().Prewarm();
        _ = services.GetRequiredService<AppProxy>();
        services.GetRequiredService<PersonaListViewModel>().EnsureBuiltinsSeeded();

        _ = services.GetRequiredService<MainViewModel>();
        _ = services.GetRequiredService<SettingsViewModel>();
        var auth = services.GetRequiredService<MolaGptAuthService>();
        var providers = services.GetRequiredService<ProviderRegistry>();
        _ = services.GetRequiredService<MolaGptProxyProvider>();
        _ = services.GetRequiredService<MolaGptLocalToolsRegistrar>();
        _ = services.GetRequiredService<CloudSyncService>();
        _ = services.GetRequiredService<UpdateCheckService>();
        _ = services.GetRequiredService<PiSidecarRuntimeManager>();
        _ = services.GetRequiredService<AppAutoUpdateService>();
        _ = services.GetRequiredService<NotificationCenter>();
        _ = services.GetRequiredService<StorageService>();
        _ = services.GetRequiredService<ServerToolActions>();
        _ = services.GetRequiredService<SlidesEditorService>();
        _ = services.GetRequiredService<SlidesPageRenderer>();
        _ = services.GetRequiredService<MemoryService>();
        _ = services.GetRequiredService<AttachmentStore>();
        _ = services.GetRequiredService<ImageWorkbenchTasks>();
        _ = services.GetRequiredService<PythonRuntimeSetup>();
        _ = services.GetRequiredService<AgentRuntimeSetup>();
        _ = services.GetRequiredService<RemoteWorkSettingsViewModel>();
        _ = services.GetRequiredService<SponsorsService>();
        _ = services.GetRequiredService<MembershipService>();
        _ = services.GetRequiredService<AppPowerModeCoordinator>();
        _ = services.GetRequiredService<ToolApprovalService>();
        _ = services.GetRequiredService<BackgroundStreamService>();
        _ = services.GetRequiredService<AppNotificationService>();
        _ = services.GetRequiredService<McpClientManager>();
        _ = services.GetRequiredService<RemoteControlHost>();

        if (!string.IsNullOrEmpty(auth.CurrentJwt)
            && !auth.IsJwtValidForUa(UserAgentProvider.FixedUa))
        {
            auth.Logout();
        }

        services.GetRequiredService<AccountSessionCoordinator>().Initialize();

        var restored = services.GetRequiredService<ProviderRestorer>().LoadSaved();
        if (restored.LostEverythingToRuntime)
            DiagnosticLog.Write("provider",
                $"{restored.RuntimeUnavailable} 个已保存的服务全部未注册：Agent 运行环境不可用。"
                + "模型选择器的本地侧会是空的。");

        var agentSettings = services.GetRequiredService<SettingsRepository>();
        var savedAgentModels = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var agent in services.GetServices<ExternalAgentProvider>())
        {
            var key = "external_agent_models_" + agent.Id;
            var saved = agentSettings.Get(key);
            if (saved is not null)
            {
                try { agent.RestoreModels(JsonSerializer.Deserialize<ProviderModel[]>(saved) ?? []); }
                catch (JsonException ex) { DiagnosticLog.Write("provider", $"模型缓存读取失败：{ex.Message}"); }
            }
            savedAgentModels[agent.Id] = saved;
            providers.Register(agent);
        }

        DiagnosticLog.Write("startup", $"prewarm diSchemaMs={Stopwatch.GetElapsedTime(started, schemaReady).TotalMilliseconds:F0} totalMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}");
        return new PrewarmedStartup(services, restored, savedAgentModels);
    }

    private static PrewarmedStartup TakeOrBuildStartup()
    {
        var task = Interlocked.Exchange(ref _prewarmedStartup, null);
        return task is not null ? task.GetAwaiter().GetResult() : BuildStartupBundle();
    }
    private TrayIconHost? _tray;
    private const string UpdateNotificationKey = "app-update";
    private const string CloudSyncNotificationKey = "cloud-sync";
    private const string CommunityNotificationKey = "community-prompt";

    private (string Path, string Sha256)? _pendingUpdateInstaller;
    private NotificationRouter? _notificationRouter;
    private Selection.SelectionAssistantService? _selectionAssistant;
    private ComputerUseOverlay? _desktopOverlay;
    private NotificationCenter? _notifications;
    private AppPowerModeCoordinator? _powerMode;
    private readonly List<IDisposable> _windowPowerSubscriptions = [];
    private long? _lastBackgroundTrim;
    private long? _lastBackgroundCollection;
    private long _allocatedAtLastCollection;
    private long _lastForegroundReconcileTicks;
    private bool _refreshingCloudDetail;
    private bool _backgroundMode;
    private bool _resourceSaving;
    private IDisposable? _inactiveCheck;
    private IDisposable? _deepIdleCheck;
    private IDisposable? _grammarCleanup;
    private bool _collecting;
    private volatile bool _shuttingDown;
    private IDisposable? _backgroundCheck;

    /// <summary>How long a window state has to hold before it counts. Sized
    /// against the ~1.5s Minimized→Normal→Minimized blip Windows emits on its
    /// own; a real restore just waits this long before leaving background mode.</summary>
    private static readonly TimeSpan BackgroundSettleDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan BackgroundTrimCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan BackgroundCollectionCooldown = TimeSpan.FromMinutes(15);

    private UiWatchdog? _uiWatchdog;

    public override void Initialize()
    {
        _uiWatchdog = new UiWatchdog(Dispatcher.UIThread);
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var waiting = Stopwatch.GetTimestamp();
            var prewarmed = TakeOrBuildStartup();
            DiagnosticLog.Write("startup", $"prewarm waitMs={Stopwatch.GetElapsedTime(waiting).TotalMilliseconds:F0}");
            _services = prewarmed.Services;
            var restored = prewarmed.RestoredProviders;
            Resources["ServerToolActions"] = _services.GetRequiredService<ServerToolActions>();
            Resources["SlidesEditorService"] = _services.GetRequiredService<SlidesEditorService>();
            CdnProxy.ConfigureProxy(_services.GetRequiredService<AppProxy>().General);
            var credentialStore = _services.GetRequiredService<CredentialStore>();

            var main = _services.GetRequiredService<MainViewModel>();
            var settings = _services.GetRequiredService<SettingsViewModel>();
            var auth = _services.GetRequiredService<MolaGptAuthService>();
            var providers = _services.GetRequiredService<ProviderRegistry>();
            var proxy = _services.GetRequiredService<MolaGptProxyProvider>();
            if (settings.IsLoggedIn && settings.ShowAccountFeatures)
                main.Chat.PrepareStartupChat(proxy);
            var localTools = _services.GetRequiredService<MolaGptLocalToolsRegistrar>();
            var cloudSync = _services.GetRequiredService<CloudSyncService>();
            var updateCheck = _services.GetRequiredService<UpdateCheckService>();
            var piSidecar = _services.GetRequiredService<PiSidecarRuntimeManager>();
            var autoUpdate = _services.GetRequiredService<AppAutoUpdateService>();
            var notifications = _services.GetRequiredService<NotificationCenter>();
            var storage = _services.GetRequiredService<StorageService>();
            var skills = _services.GetRequiredService<SkillsViewModel>();
            _notifications = notifications;

            ApplyTheme(settings.ThemeMode);
            settings.ThemeModeChanged += (_, mode) => ApplyTheme(mode);
            CornerStyles.Apply(this, settings.CornerStyle);
            settings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SettingsViewModel.CornerStyle))
                    CornerStyles.Apply(this, settings.CornerStyle);
            };

            var agentSettings = _services.GetRequiredService<SettingsRepository>();
            foreach (var agent in _services.GetServices<ExternalAgentProvider>())
            {
                var key = "external_agent_models_" + agent.Id;
                prewarmed.SavedExternalAgentModels.TryGetValue(agent.Id, out var saved);
                agent.ReplyStarted += reply => Dispatcher.UIThread.Post(() => main.Composer.ReceiveAgentReply(reply));
                // Registering again tells everyone listening that its models changed.
                agent.Changed += changed =>
                {
                    Dispatcher.UIThread.Post(() => providers.Register(changed));
                    if (changed.Status.Availability != ExternalAgentAvailability.Ready || _shuttingDown) return;
                    var json = JsonSerializer.Serialize(changed.Models);
                    if (saved == json) return;
                    try
                    {
                        agentSettings.Set(key, json);
                        saved = json;
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException ex)
                    {
                        DiagnosticLog.Write("provider", $"模型缓存写入失败：{ex.Message}");
                    }
                };
            }

            main.EnsureConversationDetailAsync = cloudSync.FetchConversationToLocalAsync;
            main.Composer.ConversationCompletedAsync = cloudSync.CompleteConversationTurnAsync;
            main.Composer.PushPlaceholderAsync = cloudSync.PushPlaceholderAsync;
            main.Composer.ConversationCompletedWithConfirmAsync = async (conversationId, runId, ct) =>
            {
                var (title, push) = await cloudSync.CompleteConversationTurnWithOutcomeAsync(conversationId, runId, ct)
                    .ConfigureAwait(false);
                return (title, push.Succeeded || string.Equals(push.Status, "deleted", StringComparison.Ordinal));
            };
            main.Composer.RefreshConversationRunAsync = cloudSync.RefreshConversationRunAsync;
            main.Composer.StreamRunLog = message => DiagnosticLog.Write("stream-run", message);
            main.Composer.IsCloudSyncEnabled = () => cloudSync.IsCloudSyncEnabled;
            main.Composer.LoadThinking = cloudSync.GetThinking;
            main.Composer.SaveThinking = cloudSync.SaveThinking;
            main.Composer.RestoreOfficialThinking();
            main.Composer.BuildCloudMessageJson = CloudSyncService.ToCloudMessageJson;
            main.Composer.ReloadConversationListAsync = () => main.ConversationList.ReloadAsync();
            main.Composer.ResponsePostProcessingFailed += message =>
                notifications.Error("回答后处理失败", message, key: "response-postprocessing");

            var voiceClient = new VoiceClient(
                _services.GetRequiredKeyedService<HttpClient>(HttpClientNames.MolaGpt),
                () => auth.CurrentJwt,
                _services.GetRequiredService<AppProxy>());
            settings.VoiceKeyVerifier = voiceClient.VerifyAsync;
            main.Composer.AttachVoice(voiceClient, new VoiceCapture());
            var voice = main.Composer.Voice!;
            voice.NoticeRaised += notice => notifications.Notify(new AppNotification
            {
                Key = "voice",
                Kind = notice.IsError ? NotifyKind.Warning : NotifyKind.Info,
                Title = notice.Text,
                Sticky = notice.OffersMicrophoneSettings,
                ActionText = notice.OffersMicrophoneSettings ? "打开麦克风设置" : null,
                Action = notice.OffersMicrophoneSettings ? OpenMicrophoneSettings : null,
            });

            WireBrowserBridgeNotifications(notifications);
            main.Composer.LocalConversationTitleAsync = (conversationId, providerId, modelId, ct) =>
                _services.GetRequiredService<ConversationTitleService>()
                    .GenerateAsync(conversationId, providerId, modelId, ct);

            cloudSync.IsDeletionPendingUndo = main.ConversationList.IsPendingUndo;
            cloudSync.LocalConversationsChanged += (_, _) =>
                Dispatcher.UIThread.Post(() => _ = main.ConversationList.ReloadAsync(), DispatcherPriority.Background);
            cloudSync.ListSynchronized += (_, _) =>
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        main.Composer.RestoreOfficialThinking();
                        _ = RefreshActiveCloudConversationAsync(cloudSync, main);
                    },
                    DispatcherPriority.Background);
            cloudSync.StatusChanged += (_, status) =>
            {
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        if (status.SessionGeneration != auth.SessionGeneration) return;
                        main.UpdateCloudSyncStatus(status.State.ToString(), status.Message, status.Timestamp);
                        PublishCloudSyncNotification(notifications, main, status);
                    },
                    DispatcherPriority.Background);
            };
            main.CloudSyncRequested = async () =>
            {
                await cloudSync.RequestForegroundSyncAsync();
                await main.ConversationList.ReloadAsync();
            };
            main.ConversationList.ConversationsDeleted += async (_, ids) =>
            {
                foreach (var id in ids)
                {
                    try { await main.Composer.StopAndDiscardConversationRunAsync(id); }
                    catch { }
                }

                // 会话的标签组归这个对话所有。对话删了标签还开着，用户就得自己去浏览器
                // 里认领一堆没人管的标签页——而它们本来就是我们开的。
                var browser = _services.GetService<BrowserControlTool>();
                if (browser is not null)
                {
                    foreach (var id in ids)
                    {
                        try { await browser.CloseSessionAsync(id, settings.BrowserToolEnabled); }
                        catch { }
                    }
                }

                var computerUse = _services.GetService<ComputerUseRuntime>();
                var grants = _services.GetService<IToolGrantStore>();
                foreach (var id in ids)
                {
                    grants?.RevokeSessionGrantsByPrefix(ComputerUseGuard.ConversationGrantPrefix(id));
                    if (computerUse is not null)
                    {
                        try { await computerUse.AbortConversationAsync(id, PythonExecutionTool.GetSessionDirectory(id)); }
                        catch { }
                    }
                }
            };
            main.ConversationList.ConversationsDeletionConfirmed += async (_, ids) =>
            {
                try { await cloudSync.PushDeletedConversationsAsync(ids); }
                catch { }
            };

            var uiServices = _services;
            var httpClients = uiServices.GetRequiredService<IHttpClientFactory>();
            var agentRuntime = uiServices.GetRequiredService<AgentRuntimeSetup>();
            var remoteWorkSettings = uiServices.GetRequiredService<RemoteWorkSettingsViewModel>();
            var mcp = uiServices.GetRequiredService<McpClientManager>();
            void ReportHistorySaveFailure(string error)
            {
                DiagnosticLog.Write("storage", $"消息保存失败：{error}");
                notifications.Error("消息保存失败", error, "message-history");
            }
            void ReportMcpUnavailable(McpServerOptions server, string error) =>
                notifications.Warning($"MCP 服务器「{server.Name}」不可用", error, "mcp-" + server.Id);
            main.Chat.HistorySaveFailed += ReportHistorySaveFailure;
            mcp.ServerUnavailable += ReportMcpUnavailable;
            main.Composer.AutoStorySummaryAsync = async (conversationId, providerId, modelId, ct) =>
            {
                try
                {
                    if (providerId is null || modelId is null || providers.FindModel(providerId, modelId) is not { } target) return;
                    using var http = httpClients.CreateClient(HttpClientNames.Byok);
                    await main.Chat.AutoSummarizeAsync(conversationId, new OneShotCompletionClient(http),
                        target.Provider, target.Model, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { notifications.Error("剧情整理失败", ex.Message, "story-summary-" + conversationId); }
            };

            var window = new MainWindow(
                main,
                providers,
                updateCheck, auth, cloudSync,
                uiServices.GetRequiredService<AttachmentStore>(),
                uiServices.GetRequiredService<ImageWorkbenchTasks>(),
                uiServices.GetRequiredService<PythonRuntimeSetup>(),
                agentRuntime, notifications, httpClients,
                uiServices.GetRequiredService<SettingsWindow>,
                uiServices.GetRequiredService<LoginWindow>,
                remoteWorkSettings,
                uiServices.GetRequiredService<SponsorsService>(),
                uiServices.GetRequiredService<MembershipService>(),
                _services.GetRequiredService<SlidesEditorService>(),
                _services.GetRequiredService<SlidesPageRenderer>(),
                _services.GetRequiredService<MemoryService>());
            var powerMode = _services.GetRequiredService<AppPowerModeCoordinator>();
            _powerMode = powerMode;
            desktop.MainWindow = window;
            var approvalService = _services.GetRequiredService<ToolApprovalService>();
            voice.SettingsRequested += window.OpenVoiceSettings;
            voice.LoginRequested += async () => await window.OpenLoginAsync(window);
            voice.SupportRequested += async () => await window.OpenMembershipAsync(window);
            SessionEvents.Attach(window, voice.SetLocked, voice.Suspend, voice.Resume);
            voice.SetVisible(true);

            // One router owns "banner, Windows toast, or wait" for every source.
            // The workbench counts as the current conversation while it is open,
            // so finishing an image you are watching stays silent.
            _notificationRouter = new NotificationRouter(
                notifications,
                _services.GetRequiredService<BackgroundStreamService>(),
                settings,
                window.Notifications,
                _services.GetRequiredService<AppNotificationService>(),
                window,
                () => main.IsImageWorkbenchVisible
                    ? window.DisplayedImageTaskId
                    : main.Chat.ConversationId,
                main.Composer.UserQuestions,
                main.Composer.Approvals,
                main.Chat.ConversationTitleOf);
            restored.ReportFailures(notifications);

            main.UpdateActionRequested = async (version, notes, downloadUrl, actionText, installerSha256) =>
            {
                var dialog = new UpdateWindow(
                    version, notes, downloadUrl, actionText, installerSha256,
                    package => BeginBackgroundUpdateDownloadAsync(main, autoUpdate, package));
                await dialog.ShowDialog<bool>(window);
            };
            main.UpdateBackgroundDownloadRequested = () =>
            {
                if (!TryCreateUpdatePackage(main, out var package)) return Task.CompletedTask;
                return BeginBackgroundUpdateDownloadAsync(main, autoUpdate, package);
            };
            main.UpdateInstallReadyRequested = () =>
            {
                if (_pendingUpdateInstaller is not { } installer) return;
                try
                {
                    AppAutoUpdateService.StartInstallerAfterExit(installer.Path, installer.Sha256);
                    desktop.TryShutdown();
                }
                catch (Exception ex)
                {
                    main.MarkUpdateFailed("无法启动更新安装：" + ex.Message);
                }
            };

            // Remote clients control MolaGPT conversations while switched on: over the account
            // relay while signed in, and over the account-less link always.
            var remoteWork = _services.GetRequiredService<RemoteControlHost>();
            var remoteSync = new SemaphoreSlim(1, 1);
            var remoteLifetime = new CancellationTokenSource();
            var remoteToken = remoteLifetime.Token;
            remoteWorkSettings.EnabledChanged += SyncRemoteWork;
            settings.PropertyChanged += OnRemoteAccountChanged;
            void OnRemoteAccountChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName != nameof(SettingsViewModel.IsLoggedIn)) return;
                remoteWork.Phones.AccountChanged();
                SyncRemoteWork();
            }
            // A code is typed at this desk, so its result shows on the settings page.
            // Announce newly paired same-account devices here.
            remoteWork.Paired += OnRemotePaired;
            void OnRemotePaired(string device, bool viaAccount)
            {
                if (!viaAccount) return;
                Dispatcher.UIThread.Post(() => notifications.Notify(new AppNotification
                {
                    Key = "remote-pair",
                    Kind = NotifyKind.Info,
                    Title = "新设备已配对",
                    Body = $"「{device}」可查看和控制本机对话",
                    ActionText = "管理",
                    Action = () => window.OpenAgentSettings(),
                    Sticky = true
                }));
            }
            SyncRemoteWork();

            void SyncRemoteWork()
            {
                if (!remoteToken.IsCancellationRequested) _ = SyncRemoteWorkAsync();
            }

            async Task SyncRemoteWorkAsync()
            {
                try
                {
                    await remoteSync.WaitAsync(remoteToken);
                    try
                    {
                        remoteToken.ThrowIfCancellationRequested();
                        var enabled = remoteWorkSettings.IsEnabled;
                        if (enabled && settings.IsLoggedIn) remoteWork.Start();
                        else await remoteWork.StopAccountAsync();
                        if (enabled) await remoteWork.StartAnonymousAsync(remoteToken);
                        else await remoteWork.StopAnonymousAsync();
                    }
                    finally { remoteSync.Release(); }
                }
                catch (OperationCanceledException) when (remoteToken.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    DiagnosticLog.Write("RemoteWork", $"sync failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            // Tray close behavior may hide the main window, so shutdown stays
            // explicit and the tray host owns the final decision.
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
            void OnMainWindowFirstOpened(object? sender, EventArgs e)
            {
                window.Opened -= OnMainWindowFirstOpened;
                DiagnosticLog.Write("startup", $"window opened elapsedMs={Environment.TickCount64 - Program.StartedAt} approval={settings.StartupApprovalMode}");
                Dispatcher.UIThread.Post(() =>
                {
                    if (_shuttingDown) return;
                    _tray = new TrayIconHost(settings, onWake: () => powerMode.NotifyForegroundIntent("tray-restore"));
                    _tray.Attach(window);
                    _tray.SettingsRequested += (_, _) =>
                    {
                        powerMode.NotifyForegroundIntent("tray-settings");
                        window.OpenSettings();
                    };
                    _tray.UpdateCheckRequested += (_, _) =>
                    {
                        powerMode.NotifyForegroundIntent("tray-update");
                        window.OpenAbout(checkUpdate: true);
                    };
                    _tray.AboutRequested += (_, _) =>
                    {
                        powerMode.NotifyForegroundIntent("tray-about");
                        window.OpenAbout();
                    };
                    _selectionAssistant = new Selection.SelectionAssistantService(settings, providers,
                        httpClients, window, powerMode);
                    _desktopOverlay = new ComputerUseOverlay(
                        uiServices.GetRequiredService<ComputerUseRuntime>(), main.Composer.StopConversation);
                    approvalService.DesktopApproved = _desktopOverlay.RecordIgnoredInputTick;
                    skills.EnsureLoaded();
                    _ = Task.Run(() =>
                    {
                        UrlSchemeRegistrar.EnsureRegistered();
                        try { credentialStore.UpgradeEncryption(); }
                        catch (Exception ex) { DiagnosticLog.Write("creds", $"凭据迁移失败：{ex.Message}"); }
                    });
                }, DispatcherPriority.Background);
            }
            window.Opened += OnMainWindowFirstOpened;
            window.PropertyChanged += OnMainWindowPropertyChanged;
            _windowPowerSubscriptions.Add(Visual.IsVisibleProperty.Changed.AddClassHandler<Window>(
                (changed, _) =>
                {
                    if (changed is not Selection.SelectionToolbarWindow) RefreshWindowPowerState(desktop, "window-visible");
                }));
            _windowPowerSubscriptions.Add(Window.WindowStateProperty.Changed.AddClassHandler<Window>(
                (_, _) => RefreshWindowPowerState(desktop, "window-state")));
            var maintenanceLifetime = new CancellationTokenSource();
            var maintenanceToken = maintenanceLifetime.Token;
            _windowPowerSubscriptions.Add(WindowBase.IsActiveProperty.Changed.AddClassHandler<Window>(
                (activeWindow, e) =>
                {
                    if (activeWindow is Selection.SelectionToolbarWindow) return;
                    UpdateInactiveState(desktop);
                    if (e.GetNewValue<bool>() && IsVisibleUnminimized(activeWindow))
                    {
                        powerMode.NotifyForegroundIntent("window-activated");
                        if (ReferenceEquals(activeWindow, window) && !_backgroundMode)
                            TriggerForegroundCloudCatchUp(cloudSync, main, maintenanceToken);
                    }
                }));
            powerMode.EnteredBackgroundIdle += OnPowerModeEnteredBackgroundIdle;
            if (_uiWatchdog is not null) powerMode.DeepIdleChanged += _uiWatchdog.SetDeepIdle;
            RefreshWindowPowerState(desktop, "startup");

            SingleInstanceHost.Attach(deepLink => Dispatcher.UIThread.Post(() =>
            {
                BringToFront(window);
                if (!string.IsNullOrEmpty(deepLink)) _ = HandleOAuthDeepLinkAsync(deepLink, window);
            }));

            var streamRunRepo = _services.GetRequiredService<StreamRunRepository>();
            void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
            {
                if (!e.IsAvailable || _shuttingDown) return;
                _ = main.Composer.ReconcileOfficialRunsAsync(main.Chat.ConversationId, maintenanceToken);
                _ = cloudSync.RequestForegroundSyncAsync(maintenanceToken, userInitiated: false);
            }
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            void OnAccountLoginChangedForStreamRuns(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName != nameof(SettingsViewModel.IsLoggedIn)) return;
                if (!settings.IsLoggedIn)
                {
                    try { streamRunRepo.DeleteAll(); } catch { }
                }
                else if (!_shuttingDown)
                {
                    _ = main.Composer.ReconcileOfficialRunsAsync(main.Chat.ConversationId, maintenanceToken);
                }
            }
            settings.PropertyChanged += OnAccountLoginChangedForStreamRuns;
            cloudSync.StartPeriodicSync();
            _ = RunStartupCloudSyncAsync(cloudSync, main.ConversationList, main.Composer, main.Chat, maintenanceToken);
            var startupStorage = Task.Run(() =>
            {
                try { storage.StartupMaintenance(); }
                catch (Exception ex) { DiagnosticLog.Write("storage", "启动清理失败：" + ex.Message); }
            });
            _ = RunStorageMaintenanceAsync(storage, startupStorage, maintenanceToken);
            var piSweepCutoff = DateTime.UtcNow;
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(45), maintenanceToken).ConfigureAwait(false);
                SweepOrphanedPiSessions(piSweepCutoff, maintenanceToken);
            }, maintenanceToken);
            _ = Task.Run(SweepOrphanedAttachments);
            _ = Task.Run(CatchUpMemoryIndex);
            WireMemoryNotifications(notifications);
            WireCommunityPrompts(
                _services.GetRequiredService<BackgroundStreamService>(),
                settings,
                notifications,
                window);
            Dispatcher.UIThread.Post(
                () => _ = RunStartupAccountRefreshAsync(
                    auth, providers, proxy, localTools, window),
                DispatcherPriority.Background);
            _ = RunUpdateCheckAsync(main, updateCheck, notifications);
            foreach (var agent in _services.GetServices<ExternalAgentProvider>())
                _ = ProbeAfterStartupAsync(agent, maintenanceToken);
            _ = RunAgentRuntimeUpdateAfterStorageAsync(piSidecar, startupStorage,
                () => agentRuntime.OfferInstall(window.OpenProviderSettings), maintenanceToken);

            desktop.ShutdownRequested += (_, _) =>
            {
                if (_uiWatchdog is not null) powerMode.DeepIdleChanged -= _uiWatchdog.SetDeepIdle;
                _uiWatchdog?.Dispose();
                if (_shuttingDown) return;
                _shuttingDown = true;
                approvalService.DesktopApproved = null;
                _desktopOverlay?.Dispose();
                _desktopOverlay = null;
                voice.Suspend();
                remoteWorkSettings.EnabledChanged -= SyncRemoteWork;
                settings.PropertyChanged -= OnRemoteAccountChanged;
                settings.PropertyChanged -= OnAccountLoginChangedForStreamRuns;
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
                remoteWork.Paired -= OnRemotePaired;
                remoteLifetime.Cancel();
                maintenanceLifetime.Cancel();
                _inactiveCheck?.Dispose();
                _backgroundCheck?.Dispose();
                _deepIdleCheck?.Dispose();
                _grammarCleanup?.Dispose();
                window.Opened -= OnMainWindowFirstOpened;
                window.PropertyChanged -= OnMainWindowPropertyChanged;
                window.ReleaseCachedViewsForShutdown();
                if (_powerMode is { } pm) pm.EnteredBackgroundIdle -= OnPowerModeEnteredBackgroundIdle;
                foreach (var sub in _windowPowerSubscriptions) sub.Dispose();
                _windowPowerSubscriptions.Clear();
                main.Chat.HistorySaveFailed -= ReportHistorySaveFailure;
                mcp.ServerUnavailable -= ReportMcpUnavailable;
                _selectionAssistant?.Dispose();
                // ShutdownRequested is synchronous, including Windows sign-out.
                // Drain captured writes before disposing their services.
                try { main.Composer.SaveInProgressMessagesAsync().GetAwaiter().GetResult(); }
                catch (Exception ex) { DiagnosticLog.Write("storage", $"退出时保存消息失败：{ex.Message}"); }
                var pendingDeletes = main.ConversationList.FlushPendingDeletes();
                if (pendingDeletes.Count > 0)
                {
                    try
                    {
                        using var flushCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                        cloudSync.PushDeletedConversationsAsync(pendingDeletes, flushCts.Token).GetAwaiter().GetResult();
                    }
                    catch { }
                }
                cloudSync.StopPeriodicSync();
                _notificationRouter?.Dispose();
                _tray?.Dispose();
                _powerMode = null;
                var services = _services;
                _services = null;
                try
                {
                    if (services?.GetService<ComputerUseRuntime>() is { } cu)
                        cu.StopAsync().WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Write("computer-use", "退出时停止驱动失败：" + ex.Message);
                }
                try { services?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                finally
                {
                    remoteLifetime.Dispose();
                    maintenanceLifetime.Dispose();
                }
            };

            // Off the dispatcher: the sidebar read is the first thing that
            // touches SQLite, and doing it inline delays the first frame.
            _ = main.ConversationList.ReloadAsync();
            _ = RunIdleJitWarmupAsync(maintenanceToken);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task ProbeAfterStartupAsync(ExternalAgentProvider agent, CancellationToken ct)
    {
        try
        {
            // Stagger the CLI launches after first paint. A manual refresh may already have finished.
            var delay = agent.Agent switch
            {
                ExternalAgentKind.Codex => 2,
                ExternalAgentKind.ClaudeCode => 5,
                ExternalAgentKind.DeepSeek => 8,
                _ => 11
            };
            await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
            if (agent.Status.Availability == ExternalAgentAvailability.Unknown)
                await agent.RefreshAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task RunIdleJitWarmupAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(900), ct).ConfigureAwait(false);
            // Warm the cheap, synchronous render paths. Language grammars
            // load on a worker only when a real code block asks for them.
            _ = MolaGPT.Presentation.MessageDocumentParser.Parse("# t\n\n- a\n\n```csharp\nvar x = 1;\n```\n\n$x^2$", ct);
            _ = Rendering.Tex.LatexNormalizer.Prepare("x^2 + y^2");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { DiagnosticLog.Write("startup", "预热文本渲染失败：" + ex.Message); }
    }

    private static async Task RunAgentRuntimeUpdateAfterStorageAsync(
        PiSidecarRuntimeManager piSidecar, Task startupStorage, Action announce, CancellationToken ct)
    {
        try
        {
            await startupStorage.WaitAsync(ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            if (piSidecar.GetCompatibleInstalled() is null || !await piSidecar.IsUpdateAvailableAsync(ct).ConfigureAwait(false))
                return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!ct.IsCancellationRequested && piSidecar.GetCompatibleInstalled() is not null)
                    announce();
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task RunStorageMaintenanceAsync(StorageService storage, Task startup, CancellationToken ct)
    {
        try
        {
            await startup.ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
            do
            {
                try
                {
                    var result = await Task.Run(() => storage.PurgeDeletedAsync(TimeSpan.FromDays(7), compact: true, ct), ct).ConfigureAwait(false);
                    if (result.CompactError is not null) DiagnosticLog.Write("storage", "数据库整理未完成：" + result.CompactError);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { DiagnosticLog.Write("storage", "自动清理已删除对话失败：" + ex.Message); }
            } while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task RunStartupAccountRefreshAsync(
        MolaGptAuthService auth,
        ProviderRegistry providers,
        MolaGptProxyProvider proxy,
        MolaGptLocalToolsRegistrar localTools,
        MainWindow window)
    {
        var session = auth.ReadSession();
        if (!session.IsLoggedIn) return;

        try
        {
            await proxy.RefreshModelsAsync();
            DiagnosticLog.Write("startup", $"chat models={proxy.Models.Count}");
        }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFailure("startup", "refresh chat models", ex);
            // Keep the stored account available while offline. The next login or
            // account action can refresh the model list when the network returns.
        }

        if (session.Generation != auth.SessionGeneration) return;
        providers.Register(proxy);
        // Work disappearing from the picker used to leave nothing behind at all.
        // Still non-fatal — Chat must come up either way — but it is written down.
        try { await localTools.RefreshAsync(); }
        catch (Exception ex) { DiagnosticLog.WriteFailure("pi-work", "refresh startup models", ex); }

        if (session.Generation == auth.SessionGeneration)
            window.CompleteAccountLogin();
    }

    private async Task BeginBackgroundUpdateDownloadAsync(
        MainViewModel main,
        AppAutoUpdateService autoUpdate,
        AppAutoUpdateService.UpdatePackage package)
    {
        if (main.UpdateState == "Downloading") return;

        using var updateLease = _powerMode?.Acquire("app-update-download");
        main.BeginUpdateDownload();
        _notifications?.Progress(UpdateNotificationKey, $"正在下载 {package.Version}", "0%", 0);

        try
        {
            // Reported per chunk; the banner only redraws when the whole
            // percent moves, which is the most a 344px card can show anyway.
            var lastPercent = int.MinValue;
            var progress = new Progress<double?>(value =>
            {
                main.ReportUpdateDownloadProgress(value);

                var percent = value is { } fraction ? Math.Clamp((int)(fraction * 100), 0, 100) : -1;
                if (percent == lastPercent) return;
                lastPercent = percent;
                _notifications?.Progress(
                    UpdateNotificationKey, $"正在下载 {package.Version}", percent < 0 ? null : $"{percent}%", value);
            });

            _pendingUpdateInstaller = (await autoUpdate.DownloadAndVerifyAsync(package, progress), package.Sha256.Trim());
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                main.MarkUpdateReady();
                _notifications?.Notify(new AppNotification
                {
                    Key = UpdateNotificationKey,
                    Kind = NotifyKind.Success,
                    Title = "更新已就绪",
                    Body = $"{package.Version} 校验通过，重启后完成安装",
                    ActionText = "重启安装",
                    Action = () => main.UpdateInstallReadyRequested?.Invoke(),
                    Sticky = true
                });
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                main.MarkUpdateFailed("更新下载失败：" + ex.Message);
                _notifications?.Notify(new AppNotification
                {
                    Key = UpdateNotificationKey,
                    Kind = NotifyKind.Error,
                    Title = "更新下载失败",
                    Body = ex.Message,
                    ActionText = "重试",
                    Action = () => _ = main.UpdateBackgroundDownloadRequested?.Invoke()
                });
            });
        }
    }

    private static bool TryCreateUpdatePackage(
        MainViewModel main,
        out AppAutoUpdateService.UpdatePackage package)
    {
        package = default!;
        if (string.IsNullOrWhiteSpace(main.UpdateLatestVersion)
            || string.IsNullOrWhiteSpace(main.UpdateDownloadUrl)
            || string.IsNullOrWhiteSpace(main.UpdateInstallerSha256)
            || !Uri.TryCreate(main.UpdateDownloadUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        package = new AppAutoUpdateService.UpdatePackage(
            main.UpdateLatestVersion,
            main.UpdateDownloadUrl,
            main.UpdateInstallerSha256,
            Path.GetFileName(uri.LocalPath));
        return true;
    }

    /// <summary>
    /// 桥断了要让人知道。
    ///
    /// 模型收到的是一句可执行的错误，但那句话只出现在工具卡里——用户可能正在别的
    /// 地方等结果，而「浏览器没开」这件事他一秒钟就能修好。这是事件不是状态（刚发生、
    /// 修好就没了），所以走横幅；同一个 key 反复替换，一次任务里连撞五次也只有一条。
    /// </summary>
    private void WireBrowserBridgeNotifications(NotificationCenter notifications)
    {
        if (_services?.GetService<BrowserActivityLog>() is not { } log) return;

        log.Recorded += (_, entry) =>
        {
            if (!entry.IsBridgeFailure) return;
            Dispatcher.UIThread.Post(() => notifications.Notify(new AppNotification
            {
                Key = "browser-bridge",
                Kind = NotifyKind.Warning,
                Title = "浏览器未连接",
                Body = "模型使用浏览器时遇到问题，本机服务或 Kimi 扩展异常。",
                ActionText = "问题排除",
                Action = () => OpenBrowserSettings()
            }));
        };
    }

    private void OpenBrowserSettings()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        if (desktop.MainWindow is MainWindow window) window.OpenBrowserSettings();
    }

    private static async Task RunUpdateCheckAsync(
        MainViewModel main,
        UpdateCheckService updateCheck,
        NotificationCenter notifications)
    {
        await Task.Delay(TimeSpan.FromSeconds(5));
        var info = await updateCheck.CheckAsync();
        if (info is null) return;

        Dispatcher.UIThread.Post(() =>
        {
            main.AnnounceUpdate(
                info.LatestVersion,
                info.DownloadUrl,
                info.Notes,
                info.ActionText,
                info.InstallerSha256);

            // "An update exists" is a state and stays on the header chip. The
            // banner only marks the moment it was found, and sticks because a
            // release the user never saw is the same as no release at all.
            notifications.Notify(new AppNotification
            {
                Key = UpdateNotificationKey,
                Kind = NotifyKind.Info,
                Title = $"发现新版本 {info.LatestVersion}",
                Body = FirstLine(info.Notes),
                ActionText = string.IsNullOrWhiteSpace(info.ActionText) ? "查看" : info.ActionText,
                Action = () => main.OpenUpdateDownloadCommand.Execute(null),
                Sticky = true
            });
        });
    }

    private static string? FirstLine(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes)) return null;
        var line = notes.ReplaceLineEndings("\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim(' ', '-', '*', '#'))
            .FirstOrDefault(l => l.Length > 0);
        return string.IsNullOrWhiteSpace(line) ? null : line;
    }

    /// <summary>
    /// Sync is mostly unattended, so only a sync the user asked for narrates
    /// itself. Failures always surface — silently not syncing is the one
    /// outcome worth interrupting for.
    /// </summary>
    private static void PublishCloudSyncNotification(
        NotificationCenter notifications,
        MainViewModel main,
        CloudSyncStatusChangedEventArgs status)
    {
        switch (status.State)
        {
            case CloudSyncState.Error:
                notifications.Notify(new AppNotification
                {
                    Key = CloudSyncNotificationKey,
                    Kind = NotifyKind.Error,
                    Title = "云同步失败",
                    Body = status.Message,
                    ActionText = "重试",
                    Action = () => main.SyncCloudCommand.Execute(null)
                });
                return;

            case CloudSyncState.Syncing when status.IsUserInitiated:
                notifications.Progress(CloudSyncNotificationKey, status.Message);
                return;

            case CloudSyncState.Success when status.IsUserInitiated:
                notifications.Success(status.Message, key: CloudSyncNotificationKey);
                return;

            case CloudSyncState.Idle:
            case CloudSyncState.Disabled:
                notifications.Dismiss(CloudSyncNotificationKey);
                return;
        }
    }

    private async Task RefreshActiveCloudConversationAsync(
        CloudSyncService cloudSync,
        MainViewModel main)
    {
        var cid = main.Chat.ConversationId;
        if (_shuttingDown || _refreshingCloudDetail || string.IsNullOrWhiteSpace(cid)
            || main.Composer.IsSending)
            return;

        try
        {
            if (!cloudSync.IsCloudSyncEnabled || main.Chat.HasUnsettledOfficialRun(cid) || !cloudSync.NeedsDetailRefresh(cid))
                return;
            _refreshingCloudDetail = true;
            if (await cloudSync.FetchConversationToLocalAsync(cid)
                && !_shuttingDown && !main.Composer.IsSending && !main.Chat.HasUnsettledOfficialRun(cid))
                await main.Chat.ReloadIfDisplayedAsync(cid);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("sync", $"refresh active conversation failed: {ex.Message}");
        }
        finally { _refreshingCloudDetail = false; }
    }

    private static async Task RunStartupCloudSyncAsync(
        CloudSyncService cloudSync,
        ConversationListViewModel conversations,
        ComposerViewModel composer,
        ChatViewModel chat,
        CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            // Nobody asked for this one, so it stays silent unless it fails.
            await cloudSync.RequestForegroundSyncAsync(ct, userInitiated: false).ConfigureAwait(false);
            if (!ct.IsCancellationRequested)
                await Dispatcher.UIThread.InvokeAsync(() => conversations.ReloadAsync(ct), DispatcherPriority.Background)
                    .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch { }

        if (!ct.IsCancellationRequested)
        {
            try { await composer.ReconcileOfficialRunsAsync(chat.ConversationId, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { DiagnosticLog.Write("stream-runs", "启动恢复失败：" + ex.Message); }
        }
    }

    private void SweepOrphanedPiSessions(DateTime cutoff, CancellationToken ct)
    {
        if (_services is null || ct.IsCancellationRequested) return;
        try
        {
            var live = _services.GetRequiredService<ConversationRepository>()
                .ListAll()
                .Select(conversation => conversation.Id)
                .ToArray();
            var children = _services.GetRequiredService<MessageRepository>().ListSubagentSessionKeys();
            if (children is null)
            {
                DiagnosticLog.Write("pi-work", "子会话引用扫描不完整，跳过文件清理。");
                return;
            }
            if (ct.IsCancellationRequested) return;
            var removed = new PiWorkSessionSweeper(PiWorkSidecarLocator.SessionRoot).Sweep(live, children, cutoff, ct);
            if (removed > 0) DiagnosticLog.Write("pi-work", $"清理了 {removed} 个无主的 Pi 会话文件");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("pi-work", "清理 Pi 会话文件失败：" + ex.Message);
        }
    }

    /// <summary>
    /// Fold whatever accumulated while memory was off (or while the app was
    /// closed) into the search index, once, off the UI thread. Only messages
    /// newer than the last watermark are touched, so the steady-state cost is a
    /// single empty query.
    /// </summary>
    private void CatchUpMemoryIndex()
    {
        if (_services is null) return;
        try
        {
            var settings = _services.GetRequiredService<SettingsViewModel>();
            if (!settings.MemoryEnabled || !settings.MemoryRecallEnabled) return;
            _services.GetRequiredService<MemoryService>().EnsureIndexCurrent();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("memory", "建立记忆检索索引失败：" + ex.Message);
        }
    }

    /// <summary>
    /// Automatic consolidation reports through the one notification system.
    /// A short banner, and only when something was actually written — a pass
    /// that found nothing is not an event.
    /// </summary>
    private void WireMemoryNotifications(NotificationCenter notifications)
    {
        if (_services is null) return;
        _services.GetRequiredService<MemoryConsolidator>().Completed += (_, report) =>
            notifications.Success("记忆整理完成", report.Describe(), key: "memory-consolidation");
    }

    private static void WireCommunityPrompts(
        BackgroundStreamService streams,
        SettingsViewModel settings,
        NotificationCenter notifications,
        MainWindow window)
    {
        streams.TaskCompleted += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            var count = settings.CompletedTurnCount + 1;
            settings.CompletedTurnCount = count;

            if (!window.IsActive || !window.IsVisible || window.WindowState == WindowState.Minimized)
                return;

            if (count >= 5 && !settings.GitHubStarPromptShown)
            {
                settings.GitHubStarPromptShown = true;
                notifications.Notify(new AppNotification
                {
                    Key = CommunityNotificationKey,
                    Kind = NotifyKind.Info,
                    Title = "觉得 MolaGPT Desktop 好用？",
                    Body = "欢迎在 GitHub 点亮 Star，让更多人发现这个开源项目。",
                    ActionText = "前往 Star",
                    Action = () => CommunityLinks.TryOpenBrowser(CommunityLinks.GitHubUrl),
                    Sticky = true
                });
                return;
            }

            if (count >= 15 && !settings.AfdianSupportPromptShown)
            {
                settings.AfdianSupportPromptShown = true;
                if (settings.IsDonor) return;
                notifications.Notify(new AppNotification
                {
                    Key = CommunityNotificationKey,
                    Kind = NotifyKind.Info,
                    Title = "支持 MolaGPT 持续维护",
                    Body = "支持项目可解锁更多模型与额度。",
                    ActionText = "查看支持方案",
                    Action = () => window.OpenSupport(),
                    Sticky = true
                });
            }
        });
    }

    private void SweepOrphanedAttachments()
    {
        if (_services is null) return;
        try
        {
            var removed = AttachmentStoreSweeper.Sweep(
                _services.GetRequiredService<AttachmentStore>(),
                _services.GetRequiredService<MessageRepository>());
            if (removed > 0) DiagnosticLog.Write("attachments", $"清理了 {removed} 个无引用的附件文件");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("attachments", "清理附件文件失败：" + ex.Message);
        }
    }

    private async Task HandleOAuthDeepLinkAsync(string url, MainWindow window)
    {
        if (_services is null
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, UrlSchemeRegistrar.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, "oauth_callback", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.Port != -1 || !string.IsNullOrEmpty(uri.Fragment)
            || (uri.AbsolutePath.Length != 0 && uri.AbsolutePath != "/")
            || !LoginWindow.HasPendingExternalLogin)
        {
            return;
        }

        string? code = null;
        string? state = null;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator < 0) continue;
            var key = Uri.UnescapeDataString(pair[..separator]);
            var value = Uri.UnescapeDataString(pair[(separator + 1)..]);
            if (key == "code")
            {
                if (code is not null) return;
                code = value;
            }
            else if (key == "state")
            {
                if (state is not null) return;
                state = value;
            }
        }

        var auth = _services.GetRequiredService<MolaGptAuthService>();
        if (!string.IsNullOrEmpty(code))
        {
            LoginResult result;
            try
            {
                result = await auth.ExchangeOAuthCodeAsync(code, state);
            }
            catch (Exception ex)
            {
                LoginWindow.NotifyExternalLoginCompleted(false, $"第三方登录失败：{ex.Message}");
                return;
            }
            if (!result.Success)
            {
                LoginWindow.NotifyExternalLoginCompleted(false, result.ErrorMessage ?? "授权码兑换失败，请重新登录。", result.AppealToken);
                return;
            }
        }
        else
        {
            return;
        }

        var session = auth.ReadSession();
        try
        {
            var proxy = _services.GetRequiredService<MolaGptProxyProvider>();
            await proxy.RefreshModelsAsync();
            if (session.Generation != auth.SessionGeneration) return;
            _services.GetRequiredService<ProviderRegistry>().Register(proxy);
            try { await _services.GetRequiredService<MolaGptLocalToolsRegistrar>().RefreshAsync(); }
            catch { }
        }
        catch
        {
            // The token is already stored; model discovery will retry on the next
            // account action or application start.
        }

        if (session.Generation != auth.SessionGeneration || !session.IsLoggedIn)
        {
            LoginWindow.NotifyExternalLoginCompleted(false, "登录状态已变化，请重新登录。");
            return;
        }
        if (!LoginWindow.NotifyExternalLoginCompleted(true))
            window.CompleteAccountLogin();
    }

    /// <summary>
    /// 进入后台时释放空闲资源，正在运行的任务继续执行。
    /// </summary>
    private void OnMainWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Window.IsVisibleProperty && e.Property != Window.WindowStateProperty) return;
        if (sender is not Window window) return;

        // Windows reports a minimized window as Normal for a moment and flips it
        // back ~1.5s later — the change arrives from DefWindowProc, with no app
        // code on the stack, so there is nothing to suppress at the source. Read
        // at face value it looks like the user came back, which resumes cloud
        // sync and re-prewarms a sidecar for a window still sitting in the
        // taskbar. So settle first and then read the state that lasted.
        _backgroundCheck?.Dispose();
        _backgroundCheck = DispatcherTimer.RunOnce(() =>
        {
            _backgroundCheck = null;
            var background = !IsVisibleUnminimized(window);
            if (_backgroundMode == background) return;
            _backgroundMode = background;
            if (background) EnterBackground();
            else ExitBackground();
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                RefreshWindowPowerState(desktop, "main-window-settled");
        }, BackgroundSettleDelay);
    }

    private static void OpenMicrophoneSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:privacy-microphone") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Settings app unavailable; nothing more to offer.
        }
    }

    private static bool IsVisibleUnminimized(Window window) =>
        window.IsVisible && window.WindowState != WindowState.Minimized;

    private void RefreshWindowPowerState(IClassicDesktopStyleApplicationLifetime desktop, string reason)
    {
        // The main window can report Normal before its restore has settled.
        // A real activation and a visible secondary window still promote QoS immediately.
        var hasVisible = false;
        foreach (var window in desktop.Windows)
        {
            if (window is Selection.SelectionToolbarWindow || !IsVisibleUnminimized(window)) continue;
            if (ReferenceEquals(window, desktop.MainWindow) && _backgroundMode && !window.IsActive) continue;
            hasVisible = true;
            break;
        }
        _uiWatchdog?.SetVisible(hasVisible);
        _powerMode?.SetHasVisibleWindow(hasVisible, reason);
    }

    private void UpdateInactiveState(IClassicDesktopStyleApplicationLifetime desktop)
    {
        _inactiveCheck?.Dispose();
        _inactiveCheck = null;
        if (_shuttingDown || _backgroundMode) return;
        if (desktop.Windows.Any(w => w is not Selection.SelectionToolbarWindow && w.IsActive))
        {
            SetResourceSaving(false);
            return;
        }
        _inactiveCheck = DispatcherTimer.RunOnce(() =>
        {
            if (_backgroundMode || _shuttingDown) return;
            if (_powerMode is { HasActiveWork: true })
            {
                UpdateInactiveState(desktop);
                return;
            }
            SetResourceSaving(true);
            CodeHighlighter.TrimForBackground();
            ImageSourceLoader.TrimForBackground();
        }, TimeSpan.FromMinutes(5));
    }

    private void SetResourceSaving(bool enabled)
    {
        if (_services is null || _resourceSaving == enabled) return;
        _resourceSaving = enabled;
        _services.GetRequiredService<PiRuntime>().SetBackgroundMode(enabled);
        _services.GetRequiredService<CloudSyncService>().SetWindowInactive(enabled);
        foreach (var agent in _services.GetServices<ExternalAgentProvider>())
            agent.SetBackgroundMode(enabled);
    }

    private void EnterBackground()
    {
        _inactiveCheck?.Dispose();
        _services?.GetService<MainViewModel>()?.Composer.Voice?.SetVisible(false);
        SetResourceSaving(true);
        _services?.GetRequiredService<CloudSyncService>().SetBackgroundMode(true);
        if (_powerMode is { } power && power.IsIdleAtGeneration(out var generation))
            TryExecuteBackgroundTrim(generation);
    }

    private void OnPowerModeEnteredBackgroundIdle(long idleGeneration) =>
        Dispatcher.UIThread.Post(() => TryExecuteBackgroundTrim(idleGeneration));

    private void TryExecuteBackgroundTrim(long generation)
    {
        if (_shuttingDown || !_backgroundMode || _services is null || _powerMode is not { } power
            || !power.MatchesIdleGeneration(generation)) return;

        _ = _services.GetRequiredService<ComputerUseRuntime>().TrimIdleAsync(background: true);
        _services.GetRequiredService<McpClientManager>().TrimIdle();
        _deepIdleCheck?.Dispose();
        _deepIdleCheck = DispatcherTimer.RunOnce(() =>
        {
            if (_backgroundMode && !_shuttingDown && !_collecting && power.MatchesIdleGeneration(generation))
                _ = Task.Run(() => power.EnterDeepIdle(generation));
        }, TimeSpan.FromMinutes(2));
        _grammarCleanup?.Dispose();
        _grammarCleanup = DispatcherTimer.RunOnce(() =>
        {
            if (_backgroundMode && !_shuttingDown && power.MatchesIdleGeneration(generation)
                && CodeHighlighter.TrimForBackground(deep: true))
                _ = CollectDeepGrammarReleaseAsync(power, generation);
        }, TimeSpan.FromMinutes(15));

        var now = Stopwatch.GetTimestamp();
        if (_collecting || _lastBackgroundTrim is { } last && Stopwatch.GetElapsedTime(last, now) < BackgroundTrimCooldown)
            return;
        CodeHighlighter.TrimForBackground();
        ImageSourceLoader.TrimForBackground();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow mainWindow })
            mainWindow.TrimCachedViewsForBackground();
        _ = CollectBackgroundAsync(power, generation, _services.GetRequiredService<MolaGptDatabase>(),
            _services.GetRequiredService<SlidesPageRenderer>());
    }

    private async Task CollectBackgroundAsync(AppPowerModeCoordinator power, long generation,
        MolaGptDatabase database, SlidesPageRenderer slides)
    {
        _collecting = true;
        try
        {
            var before = GC.GetTotalMemory(false);
            var collected = await Task.Run(() =>
            {
                if (_shuttingDown || !power.MatchesIdleGeneration(generation)) return false;
                slides.TrimForBackground();
                ImageSourceLoader.EvictRemoteBytes();
                database.TrimIdleConnections();
                // The last GC snapshot cannot see objects we just unrooted.
                if (_lastBackgroundCollection is { } last && Stopwatch.GetElapsedTime(last) < BackgroundCollectionCooldown)
                    return false;
                if (GC.GetTotalAllocatedBytes() - _allocatedAtLastCollection < 64L * 1024 * 1024) return false;
                if (_shuttingDown || !power.MatchesIdleGeneration(generation)
                    || System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion) return false;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                return true;
            });
            if (power.MatchesIdleGeneration(generation)) _lastBackgroundTrim = Stopwatch.GetTimestamp();
            if (collected)
            {
                DiagnosticLog.Write("performance", $"background gc managedBefore={before} managedAfter={GC.GetTotalMemory(false)}");
                _lastBackgroundCollection = Stopwatch.GetTimestamp();
                _allocatedAtLastCollection = GC.GetTotalAllocatedBytes();
            }
            if (!_shuttingDown && power.MatchesIdleGeneration(generation))
                await TrimGraphicsForBackgroundAsync(generation);
        }
        catch (Exception ex) { DiagnosticLog.Write("app", $"background trim: {ex.Message}"); }
        finally { _collecting = false; }
    }

    private async Task CollectDeepGrammarReleaseAsync(AppPowerModeCoordinator power, long generation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            if (_shuttingDown || !_backgroundMode || _collecting || !power.MatchesIdleGeneration(generation)) return;
            _collecting = true;
            try
            {
                var collected = await Task.Run(() =>
                {
                    if (_shuttingDown || !power.MatchesIdleGeneration(generation)
                        || System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion)
                        return false;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    power.EnterDeepIdle(generation, forceWorkingSetTrim: true);
                    return true;
                });
                if (collected)
                {
                    _lastBackgroundCollection = Stopwatch.GetTimestamp();
                    _allocatedAtLastCollection = GC.GetTotalAllocatedBytes();
                }
            }
            finally { _collecting = false; }
        }
        catch (Exception ex) { DiagnosticLog.Write("app", $"deep grammar trim: {ex.Message}"); }
    }

    private async Task TrimGraphicsForBackgroundAsync(long generation)
    {
        try
        {
            var compositor = Compositor.TryGetDefaultCompositor();
            if (compositor is null) return;
            var feature = await compositor.TryGetRenderInterfaceFeature(
                typeof(IOpenGlTextureSharingRenderInterfaceContextFeature));
            if (!_backgroundMode || _powerMode?.MatchesIdleGeneration(generation) != true || feature is not IPlatformGraphicsContext graphics) return;

            using var current = graphics.EnsureCurrent();
            using var process = Process.GetCurrentProcess();
            var angle = process.Modules.Cast<ProcessModule>().FirstOrDefault(module =>
                string.Equals(module.ModuleName, "av_libglesv2.dll", StringComparison.OrdinalIgnoreCase));
            if (angle is null) return;

            var getProc = Marshal.GetDelegateForFunctionPointer<EglGetProcAddress>(
                NativeLibrary.GetExport(angle.BaseAddress, "EGL_GetProcAddress"));
            var getDisplayAddress = getProc("eglGetCurrentDisplay");
            var queryDisplayAddress = getProc("eglQueryDisplayAttribEXT");
            var queryDeviceAddress = getProc("eglQueryDeviceAttribEXT");
            if (getDisplayAddress == 0 || queryDisplayAddress == 0 || queryDeviceAddress == 0) return;
            var display = Marshal.GetDelegateForFunctionPointer<EglGetCurrentDisplay>(getDisplayAddress)();
            var queryDisplay = Marshal.GetDelegateForFunctionPointer<EglQueryAttribute>(queryDisplayAddress);
            var queryDevice = Marshal.GetDelegateForFunctionPointer<EglQueryAttribute>(queryDeviceAddress);
            if (queryDisplay(display, 0x322C, out var eglDevice) == 0
                || queryDevice(eglDevice, 0x33A1, out var d3dDevice) == 0 || d3dDevice == 0) return;

            var iid = new Guid("6007896c-3244-4afd-bf18-a6d3beda5023");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3dDevice, in iid, out var dxgiDevice));
            try
            {
                // IDXGIDevice3::Trim follows the 17 inherited COM methods.
                var trim = Marshal.GetDelegateForFunctionPointer<DxgiTrimDevice>(
                    Marshal.ReadIntPtr(Marshal.ReadIntPtr(dxgiDevice), 17 * IntPtr.Size));
                trim(dxgiDevice);
            }
            finally
            {
                Marshal.Release(dxgiDevice);
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("rendering", "后台图形缓存回收失败：" + ex.Message);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint EglGetProcAddress([MarshalAs(UnmanagedType.LPStr)] string name);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint EglGetCurrentDisplay();
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EglQueryAttribute(nint handle, int attribute, out nint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DxgiTrimDevice(nint device);

    private void TriggerForegroundCloudCatchUp(CloudSyncService cloudSync, MainViewModel main, CancellationToken ct)
    {
        if (_shuttingDown) return;
        _ = cloudSync.TrySyncIfStaleAsync(CloudSyncService.ForegroundCatchUpInterval, ct);
        TryReconcileForegroundRuns(main, ct);
    }

    private void TryReconcileForegroundRuns(MainViewModel main, CancellationToken ct)
    {
        if (_shuttingDown) return;
        var nowTicks = DateTime.UtcNow.Ticks;
        var prevTicks = Interlocked.Read(ref _lastForegroundReconcileTicks);
        if (nowTicks - prevTicks < CloudSyncService.ForegroundCatchUpInterval.Ticks) return;
        if (Interlocked.CompareExchange(ref _lastForegroundReconcileTicks, nowTicks, prevTicks) != prevTicks) return;
        _ = main.Composer.ReconcileOfficialRunsAsync(main.Chat.ConversationId, ct);
    }

    private void ExitBackground()
    {
        _services?.GetService<MainViewModel>()?.Composer.Voice?.SetVisible(true);
        _deepIdleCheck?.Dispose();
        _grammarCleanup?.Dispose();
        SetResourceSaving(false);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) UpdateInactiveState(desktop);
        _services?.GetRequiredService<CloudSyncService>().SetBackgroundMode(false);
        var main = _services?.GetService<MainViewModel>();
        if (main is not null)
            TryReconcileForegroundRuns(main, CancellationToken.None);
    }

    private void BringToFront(Window window)
    {
        _powerMode?.NotifyForegroundIntent("bring-to-front");
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (!window.IsVisible) window.Show();
        window.Activate();
    }

    private void ApplyTheme(ThemeMode mode)
    {
        DiagnosticLog.Write("rendering", $"theme={mode}");
        RequestedThemeVariant = mode switch
        {
            ThemeMode.Light => ThemeVariant.Light,
            ThemeMode.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
    }
}
