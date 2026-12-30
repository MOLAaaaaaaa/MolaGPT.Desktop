using DiagnosticLog = MolaGPT.Desktop.Services.DiagnosticLog;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Agents.Pi;
using MolaGPT.Core.Chat.Providers;
using MolaGPT.Core.Models;
using MolaGPT.Presentation.Artifacts;
using MolaGPT.Storage;
using MolaGPT.Storage.Repositories;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.ViewModels;

/// <summary>
/// View model for the active chat. Holds the message list, the active
/// (provider, model) pair, streaming state, hint chips for the welcome screen
/// and, when available, the SQLite-backed message repository.
/// </summary>
public sealed partial class ChatViewModel : ObservableObject
{
    // Bulk-capable so opening a conversation publishes one collection change
    // instead of one per message: every Add is a separate notification, and the
    // transcript turns each into its own row insert, so a 10-message
    // conversation used to raise ~300 CollectionChanged events on the UI thread
    // before the first frame. Streaming still appends one message at a time.
    private readonly BulkObservableCollection<MessageViewModel> _messages = new();
    public ObservableCollection<MessageViewModel> Messages => _messages;
    public MessageViewModel? LatestAssistant { get; private set; }

    /// <summary>
    /// Session-level artifacts: fences the answers produced (published by the
    /// transcript as it parses them) plus files in the conversation's Python
    /// working directory (rescanned via <see cref="RefreshArtifacts"/>).
    /// </summary>
    public ArtifactWorkspace ArtifactWorkspace { get; }

    public ObservableCollection<ArtifactItemViewModel> Artifacts => ArtifactWorkspace.Items;

    /// <summary>True when the current conversation has at least one artifact;
    /// drives the header toggle's badge / enabled state.</summary>
    public bool HasArtifacts => Artifacts.Count > 0;

    /// <summary>Artifact count for the header badge.</summary>
    public int ArtifactCount => Artifacts.Count;

    /// <summary>Raised after <see cref="RefreshArtifacts"/> rescans the working
    /// directory. Carries whether this refresh found a generated file that
    /// should open the panel.</summary>
    public event EventHandler<bool>? ArtifactsRefreshed;

    /// <summary>A transcript chip asked for something done with its artifact.</summary>
    public event EventHandler<ArtifactActionEventArgs>? ArtifactActionRequested;

    /// <summary>
    /// Rescans the conversation's working directory. Cheap directory
    /// enumeration; safe on the UI thread after a tool run, an upload, or a
    /// conversation load. Fences are not touched — the transcript owns those.
    /// </summary>
    public void RefreshArtifacts(bool autoOpenNewFiles = false)
    {
        var scanned = string.IsNullOrEmpty(ConversationId) || ActiveProvider?.Kind == ProviderKind.MolaGptProxy
            ? Array.Empty<MolaGPT.Core.Chat.Tools.PythonExecution.WorkspaceArtifact>()
            : MolaGPT.Core.Chat.Tools.PythonExecution.WorkspaceArtifactScanner.Scan(ConversationId, WorkDirectory ?? ActiveProject?.Path);

        var hasNewFiles = ArtifactWorkspace.SetPhysical(scanned);
        ArtifactsRefreshed?.Invoke(this, autoOpenNewFiles && hasNewFiles);
    }

    /// <summary>
    /// Canvas formats the user reads in the answer as ordinary code blocks
    /// rather than as chips. Pushed from settings; each fence can still be
    /// switched on its own in the transcript.
    /// </summary>
    [ObservableProperty] private IReadOnlySet<ArtifactRenderKind> _codeFenceKinds = new HashSet<ArtifactRenderKind>();

    /// <summary>Called by the transcript chip for the fence at <paramref name="ordinal"/>
    /// in <paramref name="message"/>.</summary>
    public void RequestArtifactAction(MessageViewModel message, int ordinal, ArtifactAction action)
    {
        var item = ArtifactWorkspace.FindItem(message, ordinal);
        if (item is null) return;
        var version = item.IndexOfVersion(message, ordinal);
        ArtifactActionRequested?.Invoke(this, new ArtifactActionEventArgs(item, version, action));
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStart))] private string? _conversationId;
    [ObservableProperty] private string _conversationTitle = "新对话";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBYOKActive))]
    [NotifyPropertyChangedFor(nameof(CurrentMode))]
    [NotifyPropertyChangedFor(nameof(IsWork))]
    private IChatProvider? _activeProvider;
    [ObservableProperty] private ProviderModel? _activeModel;
    [ObservableProperty] private bool _isStreaming;
    [ObservableProperty] private string? _conversationSystemPrompt;

    /// <summary>
    /// The project this conversation works in. Chosen on a draft; stored with the
    /// conversation in <c>conversations.project_id</c> and fixed from then on.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveProject), nameof(WorkingFolders))]
    private string? _activeProjectId;

    public ProjectListViewModel? Projects { get; set; }

    public ProjectItemViewModel? ActiveProject => Projects?.Find(ActiveProjectId);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkingFolders))]
    private string? _workDirectory;
    public IReadOnlyList<string> WorkingFolders => WorkDirectory is { } dir && dir != ActiveProject?.Path
        ? [dir] : ActiveProject?.Folders ?? [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsChildConversation))]
    private string? _parentConversationId;
    public bool IsChildConversation => ParentConversationId is not null;
    [ObservableProperty] private string? _parentConversationTitle;
    [ObservableProperty] private Core.Chat.Tools.ToolPermissionMode? _dispatchLimit;

    /// <summary>
    /// Persona bound to the current conversation, or null if none.
    /// Persisted in <c>conversations.persona_id</c>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivePersona))]
    [NotifyPropertyChangedFor(nameof(ActivePersonaAvatar))]
    [NotifyPropertyChangedFor(nameof(ActivePersonaName))]
    [NotifyPropertyChangedFor(nameof(ActivePersonaSystemPrompt))]
    private string? _activePersonaId;

    /// <summary>
    /// How <see cref="ConversationSystemPrompt"/> combines with the active
    /// persona's prompt: <c>"override"</c> (default) replaces the persona
    /// prompt; <c>"append"</c> concatenates persona + "\n\n" + override.
    /// Persisted in <c>conversations.system_prompt_mode</c>.
    /// </summary>
    [ObservableProperty] private string _systemPromptMode = "override";

    /// <summary>
    /// The built-in 通用助手 prompt, i.e. what a persona's own prompt replaces.
    /// This is what <c>{{original}}</c> expands to inside a role prompt — the
    /// SillyTavern meaning of "the default prompt this override is replacing".
    /// </summary>
    public string? DefaultPersonaSystemPrompt =>
        _personas?.Find(PersonaListViewModel.BuiltinDefaultId)?.SystemPrompt is { } prompt
        && !string.IsNullOrWhiteSpace(prompt) ? prompt : null;

    /// <summary>The persona view-model bound to the current conversation, or null.</summary>
    public PersonaItemViewModel? ActivePersona => _personas?.Find(ActivePersonaId);

    /// <summary>Avatar glyph shown by Composer / Welcome / dialog whether or
    /// not a persona is bound. Returns the default robot glyph when no
    /// persona is active so XAML doesn't need FallbackValue gymnastics.</summary>
    public string ActivePersonaAvatar => ActivePersona is { } p
        ? p.DisplayAvatar
        : PersonaIconCatalog.DefaultGlyph;

    /// <summary>Display name for the active persona, or "角色" when none.</summary>
    public string ActivePersonaName => ActivePersona?.Name ?? "角色";

    /// <summary>Shortcut for the active persona's prompt text. Null when no persona is bound
    /// or the persona has an empty prompt.</summary>
    public string? ActivePersonaSystemPrompt
    {
        get
        {
            var p = ActivePersona;
            return string.IsNullOrWhiteSpace(p?.SystemPrompt) ? null : p!.SystemPrompt;
        }
    }

    /// <summary>Persona registry, exposed so XAML (WelcomeView quick-pick row,
    /// Composer picker) can bind to <c>Personas.Personas</c> without going
    /// through MainViewModel.</summary>
    public PersonaListViewModel? Personas => _personas;

    /// <summary>True when persona-related surfaces should be shown. We treat
    /// "no provider yet" as BYOK because the welcome screen needs to surface
    /// roles before the user has signed in to MolaGPT. Semantically this is
    /// "local-agent mode" (BYOK or Work) — both run the agent loop locally with
    /// the local-tools toolbar; only Chat (MolaGPT proxy) hides it.</summary>
    public bool IsBYOKActive =>
        _personas is not null && CurrentMode.IsLocalAgent() && !IsExternalAgent;

    /// <summary>Explicit three-way app mode (Byok / Chat / Work) derived from the
    /// active provider. UI-layer truth source for the sidebar mode slider, quota
    /// chip visibility, and per-mode labels. See <see cref="AppMode"/>.</summary>
    public AppMode CurrentMode => ActiveProvider.ToAppMode();

    public bool IsWork => CurrentMode.IsLocalAgent();
    /// <summary>Nothing has been said yet, so the window shows the start page.</summary>
    public bool IsStart => ConversationId is null && !IsConversationLoading && IsEmpty;

    /// <summary>True iff <see cref="Messages"/> is empty; drives welcome screen visibility.</summary>
    public bool IsEmpty => Messages.Count == 0;

    /// <summary>
    /// True while a conversation is being loaded into <see cref="Messages"/>.
    /// Drives a loading indicator so a multi-second load of a large
    /// conversation doesn't look like a frozen app. Cleared as soon as the
    /// first batch of messages is materialized (first paint), even though
    /// MarkdownPresenter may still be appending blocks for huge messages in the
    /// background.
    /// </summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsStart))] private bool _isConversationLoading;
    [ObservableProperty] private bool _autoCollapseThinking = true;

    public string? GetRoutedModelLabel(MessageViewModel message)
    {
        if (!string.IsNullOrWhiteSpace(message.RoutesModelName)) return message.RoutesModelName;
        // Older desktop messages only stored the routing key.
        if (string.IsNullOrWhiteSpace(message.RoutesModelKey)) return null;
        return _providers.GetById(MolaGptProviderIds.Proxy)?.Models
            .FirstOrDefault(model => model.MolaGptModelKey == message.RoutesModelKey)?.DisplayName
            ?? message.RoutesModelKey;
    }

    public bool IsStartupChatPending => ActiveProvider is MolaGptProxyProvider && ActiveModel is null && ConversationId is null;
    public string ActiveModelLabel => IsStartupChatPending ? "正在加载模型" :
        (IsExternalAgent ? ActiveProvider?.DisplayName : ActiveModel?.DisplayName) ?? "未选择";
    public string ActiveProviderLabel => ActiveProvider?.DisplayName ?? "未选择";

    /// <summary>
    /// Context pressure for the open conversation. Lives here rather than on the
    /// composer because it belongs to the transcript: switching conversations has to
    /// switch the reading with it, or the gauge shows one conversation's fullness
    /// over another's messages.
    /// </summary>
    public ContextGaugeViewModel ContextGauge { get; } = new();

    /// <summary>
    /// What this conversation has cost so far, summed from the per-turn snapshots.
    /// Zero — and so hidden — until a priced BYOK turn lands.
    /// </summary>
    [ObservableProperty] private ConversationSpend _spend = ConversationSpend.Empty;

    /// <summary>
    /// Recomputes from storage rather than accumulating in memory: retries replace
    /// a row's stats in place and regenerating forks a new branch, so a running
    /// total kept on this side would drift from what was actually written down.
    /// </summary>
    private async void RefreshSpend(string? conversationId)
    {
        if (_messageRepo is null || string.IsNullOrWhiteSpace(conversationId))
        {
            Spend = ConversationSpend.Empty;
            return;
        }
        var repo = _messageRepo;
        var id = conversationId;
        var spend = await Task.Run(() => ConversationSpendCalculator.From(repo.ListAll(id))).ConfigureAwait(true);
        if (ConversationId == id) Spend = spend;
    }

    private readonly ProviderRegistry _providers;
    private readonly MessageRepository? _messageRepo;
    private readonly ConversationRepository? _conversationRepo;
    private readonly PersonaListViewModel? _personas;
    private readonly SettingsRepository? _settingsRepo;
    public StreamRunRepository? StreamRunRepo { get; set; }
    internal ProviderRegistry Providers => _providers;
    internal MessageRepository? MessageRepo => _messageRepo;
    internal ConversationRepository? ConversationRepo => _conversationRepo;
    // Never None: a recording started before the first navigation must still see it change.
    private CancellationTokenSource? _navigation = new();
    internal CancellationToken NavigationToken => _navigation?.Token ?? CancellationToken.None;

    internal CancellationToken BeginNavigation(bool loading = false)
    {
        _externalChildren = [];
        _navigation?.Cancel();
        _navigation?.Dispose();
        _navigation = new CancellationTokenSource();
        IsConversationLoading = loading;
        return _navigation.Token;
    }

    internal void CompleteNavigation(CancellationToken navigation)
    {
        if (_navigation?.Token == navigation)
            IsConversationLoading = false;
    }

    /// <summary>
    /// Optional sink for timing traces, wired by the desktop layer to PerfLog.
    /// Kept as a delegate so the view-model project stays UI-free.
    /// </summary>
    public static Action<string, string?>? PerfTrace { get; set; }

    /// <summary>How many of the newest messages a conversation opens with —
    /// enough to overfill a maximized viewport so the user lands on the latest
    /// reply rather than a half-empty screen.</summary>
    private const int TailBatch = 15;

    /// <summary>
    /// The rest of the conversation: read from SQLite but deliberately not
    /// materialized into <see cref="Messages"/>. Kept in chronological order;
    /// the view pulls from the tail of this list as the user scrolls up
    /// (see <see cref="LoadOlderMessages"/>).
    /// </summary>
    private readonly List<PreparedMessage> _pendingOlderMessages = [];
    private readonly string? _piSessionRoot;

    /// <summary>True while part of this conversation's history is still parked
    /// in <see cref="_pendingOlderMessages"/>. Drives the view's scroll-up
    /// paging.</summary>
    public bool HasOlderMessages => _pendingOlderMessages.Count > 0;

    /// <summary>
    /// Raised whenever a conversation row was created or its title / updated_at
    /// moved. <see cref="ConversationListViewModel"/> subscribes so the sidebar
    /// reflects the change without a full SQLite reload.
    /// </summary>
    public event EventHandler<ConversationTouchedEventArgs>? ConversationTouched;

    /// <summary>
    /// The user just sent something by hand. The transcript jumps to the newest
    /// message even if it was scrolled up; turns that start on their own (a queued
    /// message going out, a background wake) leave the reading position alone.
    /// </summary>
    public event Action? ScrollToLatestRequested;

    public void RequestScrollToLatest() => ScrollToLatestRequested?.Invoke();

    public ChatViewModel(ProviderRegistry providers)
        : this(providers, null, null, null) { }

    public ChatViewModel(
        ProviderRegistry providers,
        MessageRepository? messageRepo,
        ConversationRepository? conversationRepo)
        : this(providers, messageRepo, conversationRepo, null) { }

    public ChatViewModel(
        ProviderRegistry providers,
        MessageRepository? messageRepo,
        ConversationRepository? conversationRepo,
        PersonaListViewModel? personas)
        : this(providers, messageRepo, conversationRepo, personas, null) { }

    public ChatViewModel(
        ProviderRegistry providers,
        MessageRepository? messageRepo,
        ConversationRepository? conversationRepo,
        PersonaListViewModel? personas,
        SettingsRepository? settingsRepo,
        string? piSessionRoot = null)
    {
        _providers = providers;
        _messageRepo = messageRepo;
        _conversationRepo = conversationRepo;
        _personas = personas;
        _settingsRepo = settingsRepo;
        _piSessionRoot = piSessionRoot;
        ArtifactWorkspace = new ArtifactWorkspace(() => _messages);
        ArtifactWorkspace.Changed += (_, _) =>
        {
            OnPropertyChanged(nameof(HasArtifacts));
            OnPropertyChanged(nameof(ArtifactCount));
        };

        Messages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(IsStart));
            UpdateLatestAssistantFlags();
        };
        _providers.Changed += (_, _) => RefreshActiveModelAfterProviderChange();

        // When the user edits the active persona's prompt, the resolved
        // ActivePersonaSystemPrompt changes value-wise even if the id didn't.
        if (_personas is not null)
            _personas.PersonasChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(ActivePersona));
                OnPropertyChanged(nameof(ActivePersonaAvatar));
                OnPropertyChanged(nameof(ActivePersonaName));
                OnPropertyChanged(nameof(ActivePersonaSystemPrompt));
                RefreshInteractionMode();
            };

        ActivePersonaId = ResolveDefaultPersonaId();
        _startupModelPending = _settingsRepo?.Get(SettingsViewModel.StartupModelIdKey) is not null;
        TryAutoPickActive();
    }

    /// <summary>
    /// Chat and Work register only after sign-in, well after the first auto-pick.
    /// Until the user or a conversation chooses a model, the startup model takes
    /// over as soon as it shows up.
    /// </summary>
    private bool _startupModelPending;

    /// <summary>
    /// False while 显示 MolaGPT 账号入口 is off. The sidebar then hides account
    /// conversations, so neither the model picker nor auto-pick lands on an
    /// account provider.
    /// </summary>
    public bool AccountProvidersAllowed { get; set; } = true;

    // In automatic mode keep the restored local selection. For a configured
    // Chat model, show its provider before the account model list arrives.
    public void PrepareStartupChat(MolaGptProxyProvider proxy)
    {
        if (ConversationId is not null) return;
        var startupProvider = _settingsRepo?.Get(SettingsViewModel.StartupProviderIdKey);
        if (_startupModelPending ? startupProvider != proxy.Id : ActiveProvider is not null) return;

        ActiveModel = null;
        ActiveProvider = proxy;
        DiagnosticLog.Write("startup", $"chat pending explicit={_startupModelPending}");
    }

    /// <summary>If no provider is currently active, pick the startup model, or else
    /// the first registered one.</summary>
    public void TryAutoPickActive()
    {
        if (IsStartupChatPending) return;
        if (ActiveProvider is not null && ActiveModel is not null) return;
        if (ResolveStartupModel() is { } startup)
        {
            _startupModelPending = false;
            DiagnosticLog.Write("startup", $"preferred model resolved kind={startup.Provider.Kind}");
            SetActive(startup.Provider, startup.Model);
            return;
        }
        var first = _providers.Providers
            .FirstOrDefault(p => p.Kind != ProviderKind.ExternalAgent && p.Models.Count > 0
                                 && (AccountProvidersAllowed || !MolaGptProviderIds.IsMolaGptAccount(p.Id)));
        if (first is null) return;
        ActiveProvider = first;
        ActiveModel = first.Models[0];
    }

    public void SetActive(IChatProvider provider, ProviderModel model)
    {
        ActiveProvider = provider;
        ActiveModel = model;
    }

    public bool SetActiveByIds(string? providerId, string? modelId, bool ignoreConversationBoundary = false)
    {
        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId))
            return false;

        var resolved = _providers.FindModel(providerId, modelId);
        if (resolved is null) return false;
        if (!ignoreConversationBoundary && !CanSwitchToProvider(resolved.Value.Provider))
            return false;

        ApplyModelChoice(resolved.Value.Provider, resolved.Value.Model);
        return true;
    }

    public bool CanSwitchToProvider(IChatProvider provider)
    {
        // Boundary is by capability, not wallet: a Chat (cloud) conversation can
        // only continue with the proxy; a local-agent conversation (Work or BYOK)
        // can continue with either local-tools or any BYOK provider. An external
        // agent keeps the conversation's history itself, so nothing else can take over.
        return ConversationId is not { } id || CanContinueWith(id, provider);
    }

    internal bool CanContinueWith(string conversationId, IChatProvider provider)
    {
        if (_conversationRepo?.Get(conversationId)?.ProviderId is not { Length: > 0 } current) return true;
        if (ExternalAgents.IsExternal(current) || provider.Kind == ProviderKind.ExternalAgent) return provider.Id == current;
        return (current == MolaGptProviderIds.Proxy) == (provider.Kind == ProviderKind.MolaGptProxy);
    }

    // ===== Three-way mode slider (BYOK / Chat / Work) =====
    // The slider is the UI truth source for AppMode. Switching modes routes to
    // each mode's representative provider: Chat → molagpt-proxy, Work →
    // molagpt-local-tools, BYOK → the user's last-chosen BYOK provider (or the
    // first registered one). The active provider drives CurrentMode back, so the
    // slider thumb always reflects reality. Per-mode (provider,model) memory
    // persists via SettingsRepository.

    private const string ModeLastProviderKeyPrefix = "mode_last_provider_";
    private const string ModeLastModelKeyPrefix = "mode_last_model_";

    internal (IChatProvider Provider, ProviderModel Model)? ResolveUserModel(string providerId, string modelId) =>
        AccountProvidersAllowed || !MolaGptProviderIds.IsMolaGptAccount(providerId)
            ? _providers.FindModel(providerId, modelId) : null;

    private (IChatProvider Provider, ProviderModel Model)? ResolveStartupModel() =>
        _settingsRepo?.Get(SettingsViewModel.StartupProviderIdKey) is { } providerId
        && _settingsRepo.Get(SettingsViewModel.StartupModelIdKey) is { } modelId
            ? ResolveUserModel(providerId, modelId)
            : null;

    internal void ApplyModelChoice(IChatProvider provider, ProviderModel model)
    {
        _startupModelPending = false;
        SetActive(provider, model);
        RememberModeSelection(provider.ToAppMode(), provider.Id, model.Id);
    }

    internal bool HasAccountConversation =>
        ConversationId is { } id && MolaGptProviderIds.IsMolaGptAccount(_conversationRepo?.Get(id)?.ProviderId);

    internal bool HasActiveConversation(string conversationId) =>
        _conversationRepo?.Get(conversationId) is { DeletedAt: null };

    internal (IChatProvider Provider, ProviderModel Model)? ResolveModeTarget(AppMode mode, bool molaOnly = false)
    {
        var lastAgentId = _settingsRepo?.Get(ModeLastProviderKeyPrefix + (molaOnly ? "mola" : "agent"));
        // Agents are looked up in the background after startup. Until then the last one used still counts.
        bool Usable(ExternalAgentProvider agent) => agent.Status.Availability == ExternalAgentAvailability.Ready
            || agent.Status.Availability == ExternalAgentAvailability.Unknown && agent.Id == lastAgentId;
        var eligible = _providers.Providers
            .Where(p => p.Models.Count > 0 && (AccountProvidersAllowed || !MolaGptProviderIds.IsMolaGptAccount(p.Id))
                && (p is not ExternalAgentProvider agent || !molaOnly && Usable(agent)))
            .ToArray();
        IChatProvider? provider;
        if (mode == AppMode.Chat)
            provider = eligible.FirstOrDefault(p => p.Id == MolaGptProviderIds.Proxy);
        else if (mode == AppMode.Work)
        {
            provider = eligible.FirstOrDefault(p => p.Id == lastAgentId && p.Kind != ProviderKind.MolaGptProxy)
                ?? eligible.FirstOrDefault(p => p.Id == MolaGptProviderIds.LocalTools)
                ?? eligible.FirstOrDefault(IsCustomApi)
                ?? eligible.OfType<ExternalAgentProvider>().FirstOrDefault();
        }
        else
        {
            var lastId = _settingsRepo?.Get(ModeLastProviderKeyPrefix + "byok");
            provider = eligible.FirstOrDefault(p => p.Id == lastId && IsCustomApi(p))
                ?? eligible.FirstOrDefault(IsCustomApi);
        }
        if (provider is null) return null;
        return (provider, PreferredModel(provider));
    }

    internal ProviderModel PreferredModel(IChatProvider provider)
    {
        var recalled = _settingsRepo?.Get(ModeLastModelKeyPrefix + provider.Id);
        if (recalled is not null && provider is ExternalAgentProvider { Status.Availability: ExternalAgentAvailability.Unknown })
            return _providers.FindModel(provider.Id, recalled)!.Value.Model;
        return provider.Models.FirstOrDefault(m => m.Id == recalled) ?? provider.Models[0];
    }

    private static bool IsCustomApi(IChatProvider provider) =>
        provider.Kind != ProviderKind.ExternalAgent && !MolaGptProviderIds.IsMolaGptAccount(provider.Id);

    private void RememberModeSelection(AppMode mode, string providerId, string modelId)
    {
        if (_settingsRepo is null) return;
        if (!ExternalAgents.IsExternal(providerId))
            _settingsRepo.Set(ModeLastProviderKeyPrefix + mode.ToString().ToLowerInvariant(), providerId);
        _settingsRepo.Set(ModeLastModelKeyPrefix + providerId, modelId);
        // Returning from an external agent restores the last local model, including a custom API.
        if (mode.IsLocalAgent() && !ExternalAgents.IsExternal(providerId))
            _settingsRepo.Set(ModeLastProviderKeyPrefix + "mola", providerId);
        if (mode.IsLocalAgent())
            _settingsRepo.Set(ModeLastProviderKeyPrefix + "agent", providerId);
    }

    public void SaveConversationSystemPrompt(string? prompt)
    {
        ConversationSystemPrompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt.Trim();
        if (_conversationRepo is null || string.IsNullOrEmpty(ConversationId)) return;
        var existing = _conversationRepo.Get(ConversationId!);
        if (existing is null) return;
        _conversationRepo.Upsert(existing with { SystemPrompt = ConversationSystemPrompt });
    }

    /// <summary>
    /// Bind the current conversation to a persona (or unbind by passing null).
    /// Persists immediately when a conversation row exists; otherwise the
    /// selection is captured on the first send via <see cref="InitializeConversationIfNeeded"/>.
    /// </summary>
    public void SaveActivePersona(string? personaId)
    {
        ValidateRoleModel(personaId);
        ActivePersonaId = string.IsNullOrEmpty(personaId) ? null : personaId;
        RefreshInteractionMode();

        // Before the user has said anything the conversation is still the role's
        // to configure, so the new role's defaults take over. After that the
        // conversation owns its own switches: swapping roles mid-thread to change
        // the voice must not also reset 联网 / 推理 or move the model.
        var beforeFirstTurn = !Messages.Any(message => message.Role == ChatMessage.RoleUser);
        if (beforeFirstTurn)
        {
            RoleContext.EnableNetwork = null;
            RoleContext.EnableWebFetch = null;
            RoleContext.EnableThinking = null;
            RoleContext.ReasoningEffort = null;
        }
        if (_conversationRepo?.Get(ConversationId ?? "") is { } row)
            _conversationRepo.Upsert(row with { PersonaId = ActivePersonaId });
        RoleOptionsRequested?.Invoke(!beforeFirstTurn);
        SaveRoleContext(RoleContext);
        RefreshRoleGreeting();
        if (_conversationRepo?.Get(ConversationId ?? "") is not { } existing) return;

        // Push the new persona label into the sidebar so the BYOK badge
        // refreshes without requiring a user message to be sent first.
        // Pass "" (not null) when un-binding so the sidebar treats it as
        // an explicit clear rather than "no info, keep existing".
        ConversationTouched?.Invoke(this, new ConversationTouchedEventArgs(
            ConversationId!,
            ConversationTitle,
            DateTimeOffset.FromUnixTimeMilliseconds(existing.UpdatedAt),
            existing.ProviderId,
            ActivePersonaId is null ? "" : ActivePersona?.Name));
    }

    /// <summary>
    /// Set whether the conversation-level prompt overrides or appends to the
    /// persona prompt. Accepts "override" / "append" — anything else falls
    /// back to "override".
    /// </summary>
    public void SaveSystemPromptMode(string? mode)
    {
        SystemPromptMode = string.Equals(mode, "append", StringComparison.OrdinalIgnoreCase) ? "append" : "override";
        if (_conversationRepo is null || string.IsNullOrEmpty(ConversationId)) return;
        var existing = _conversationRepo.Get(ConversationId!);
        if (existing is null) return;
        _conversationRepo.Upsert(existing with { SystemPromptMode = SystemPromptMode });
    }

    public void StartDraftConversation()
    {
        BeginNavigation();
        foreach (var existing in Messages) existing.Dispose();
        Messages.Clear();
        _pendingOlderMessages.Clear();
        _storedTaskStates.Clear();
        ConversationId = null;
        ConversationTitle = "新对话";
        ConversationSystemPrompt = null;
        ActiveProjectId = null;
        RoleContext = new();
        SetActiveLoreEntries([]);
        ActivePersonaId = ResolveDefaultPersonaId();
        SystemPromptMode = "override";
        Spend = ConversationSpend.Empty;
        RoleOptionsRequested?.Invoke(false);
        RefreshInteractionMode();
        ContextGauge.Reset();
        // New conversation has no working directory yet — clear artifacts
        // and dismiss the panel so the previous conversation's files don't stick.
        RefreshArtifacts();
        RefreshConversationTasks();
    }

    private string? ResolveDefaultPersonaId() =>
        _personas?.Find(PersonaListViewModel.BuiltinDefaultId) is not null
            ? PersonaListViewModel.BuiltinDefaultId
            : null;

    public async Task LoadConversationAsync(string conversationId, bool loadAllMessagesImmediately = false)
    {
        var navigation = BeginNavigation(loading: true);
        try { await LoadConversationAsync(conversationId, loadAllMessagesImmediately, navigation); }
        finally { CompleteNavigation(navigation); }
    }

    internal async Task LoadConversationAsync(string conversationId, bool loadAllMessagesImmediately,
        CancellationToken navigation, bool preserveModelSelection = false)
    {
        navigation.ThrowIfCancellationRequested();
        SetActiveLoreEntries([]);
        ConversationId = conversationId;
        // Cleared here and restored from the loaded messages below. Leaving it
        // cleared was the first attempt and it was wrong: reopening a conversation
        // made the gauge vanish until the user sent another turn, which reads as the
        // feature being broken rather than as "not measured yet".
        ContextGauge.Reset();
        // Dispose any existing message VMs (their elapsed timers etc.)
        // before clearing the collection.
        foreach (var existing in Messages) existing.Dispose();
        Messages.Clear();
        _pendingOlderMessages.Clear();
        _storedTaskStates.Clear();

        ConversationRow? conversationRow = null;
        if (_messageRepo is not null)
        {
            var readSw = System.Diagnostics.Stopwatch.StartNew();
            Task pendingWrites;
            lock (_messageWriteGate) pendingWrites = _messageWrites.GetValueOrDefault(conversationId) ?? Task.CompletedTask;
            await pendingWrites.WaitAsync(navigation).ConfigureAwait(
                ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            if (navigation.IsCancellationRequested) return;
            var snapshot = await Task.Run(() =>
            {
                var conversation = _conversationRepo?.Get(conversationId);
                RecoverInterruptedReply(conversationId, conversation);
                var (allRows, activeLeafId) = _messageRepo.ReadConversationSnapshot(conversationId);
            if (!_unsavedMessages.IsEmpty)
            {
                var pending = _unsavedMessages.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value);
                var withPending = allRows.Select(row => pending.Remove(row.Id, out var unsaved)
                    ? row with { Content = unsaved.CurrentAttempt.Content, Meta = BuildMessageMeta(unsaved) }
                    : row).ToList();
                foreach (var attempt in pending.Values.Where(value => value.InitialRow?.ConversationId == conversationId)
                    .OrderBy(value => value.InitialRow!.CreatedAt))
                {
                    var row = attempt.InitialRow!;
                    withPending.Add(row with { Content = attempt.CurrentAttempt.Content, Meta = BuildMessageMeta(attempt) });
                    if (row.ParentId == activeLeafId) activeLeafId = row.Id;
                }
                allRows = withPending;
            }
                var byId = allRows.ToDictionary(row => row.Id, StringComparer.Ordinal);
                var activeRows = new List<MessageRow>();
                var activeIds = new HashSet<string>(StringComparer.Ordinal);
                for (var id = activeLeafId; id is not null && byId.TryGetValue(id, out var row)
                     && activeIds.Add(id); id = row.ParentId)
                    activeRows.Add(row);
                activeRows.Reverse();

                var spend = new ConversationSpendCalculator.Accumulator();
                var messages = PrepareMessageSnapshot(activeRows, conversationId, spend, StreamRunRepo,
                    conversation?.WorkDir ?? Projects?.Find(conversation?.ProjectId)?.Path);
                ApplyBranchMetadata(messages, allRows);
                foreach (var row in allRows)
                    if (!activeIds.Contains(row.Id)) spend.Add(row.Meta);
                return (messages, conversation, spend: spend.Build());
            }).ConfigureAwait(true);
            if (navigation.IsCancellationRequested || ConversationId != conversationId)
                return;
            PerfTrace?.Invoke("load.read+meta",
                $"{readSw.Elapsed.TotalMilliseconds:N0} ms  msgs={snapshot.messages.Count}");

            conversationRow = snapshot.conversation ?? _conversationRepo?.Get(conversationId);
            ActiveProjectId = conversationRow?.ProjectId;
            var prepared = snapshot.messages;
            RestoreTaskStates(prepared);
            RestoreSubagents(conversationId, prepared, conversationRow?.ProviderId);
            Spend = snapshot.spend;

            // From the whole snapshot, not just the materialized tail: the
            // reading belongs to the conversation, and only the newest turns are
            // built up front.
            RestoreContextGauge(prepared);

            // Open at the END of the conversation. The newest messages are
            // what the user clicked to see, and materializing only those
            // keeps the cost of opening a 500-message conversation
            // proportional to the viewport instead of to the history —
            // every message we build here is a full markdown parse and
            // FlowDocument, on the UI thread. The rest waits in
            // _pendingOlderMessages until the user scrolls up.
            var materialized = new List<MessageViewModel>();
            if (loadAllMessagesImmediately)
            {
                foreach (var message in prepared)
                    materialized.Add(CreateMessageViewModel(message));
            }
            else
            {
                var tailStart = Math.Max(0, prepared.Count - TailBatch);
                for (int i = tailStart; i < prepared.Count; i++)
                    materialized.Add(CreateMessageViewModel(prepared[i]));
                if (tailStart > 0)
                    _pendingOlderMessages.AddRange(prepared.GetRange(0, tailStart));
            }
            _messages.ReplaceAll(materialized);
            OnPropertyChanged(nameof(HasOlderMessages));
            PerfTrace?.Invoke("load.materialize",
                $"{Messages.Count} shown, {_pendingOlderMessages.Count} parked");
        }

        else
        {
            conversationRow = _conversationRepo?.Get(conversationId);
            ActiveProjectId = conversationRow?.ProjectId;
        }

        WorkDirectory = conversationRow?.WorkDir;
        ParentConversationId = conversationRow?.ParentId;
        DispatchLimit = conversationRow?.CreationLimit;
        ParentConversationTitle = ParentConversationId is { } parent ? _conversationRepo?.Get(parent)?.Title : null;
        if (conversationRow is { } row2)
        {
            ConversationTitle = string.IsNullOrWhiteSpace(row2.Title) ? "新对话" : row2.Title;
            ConversationSystemPrompt = row2.SystemPrompt;
            RoleContext = RoleJson.Deserialize<ConversationRoleContext>(row2.RoleContextJson);
            ActivePersonaId = row2.PersonaId;
            SystemPromptMode = string.Equals(row2.SystemPromptMode, "append", StringComparison.OrdinalIgnoreCase)
                ? "append" : "override";
            if (!preserveModelSelection) RestoreActiveModel(row2);
            RoleOptionsRequested?.Invoke(true);
        }
        else
        {
            ConversationTitle = "新对话";
            ConversationSystemPrompt = null;
            RoleContext = new();
            ActivePersonaId = null;
            SystemPromptMode = "override";
        }

        RefreshInteractionMode();
        // Surface any artifacts already sitting in this conversation's
        // working directory (from earlier python runs / uploads).
        RefreshArtifacts();
        RefreshDispatchCards();
        RefreshConversationTasks();
        if (ActiveProvider is ExternalAgentProvider && ConversationId is { } loadedId && GetExternalThread(loadedId) is { } thread)
            _ = RestoreExternalChildrenAsync(thread, navigation);
    }

    private void RecoverInterruptedReply(string conversationId, ConversationRow? conversation)
    {
        if (_piSessionRoot is null || _messageRepo is null || conversation is null
            || conversation.ProviderId == MolaGptProviderIds.Proxy) return;
        var last = _messageRepo.GetActiveLeaf(conversationId);
        if (last is null || last.Role != ChatMessage.RoleUser) return;
        var recovered = PiSessionRecovery.Recover(_piSessionRoot, conversationId, last.CreatedAt, last.Content);
        if (recovered.Chunks.Count == 0) return;

        using var message = new MessageViewModel(ChatMessage.RoleAssistant, string.Empty,
            DateTimeOffset.FromUnixTimeMilliseconds(last.CreatedAt + 1))
        {
            ParentMessageId = last.Id,
            ModelLabel = conversation.ModelId,
            ProviderLabel = _providers.GetById(conversation.ProviderId ?? string.Empty)?.DisplayName,
            PersonaId = conversation.PersonaId,
            WasStopped = recovered.HasUnfinishedTurn
        };
        foreach (var chunk in recovered.Chunks)
        {
            if (chunk.DeltaThinking is { } thinking) message.AppendThinking(thinking);
            if (chunk.DeltaText is { } text) message.AppendDelta(text);
            if (chunk.Tool is { } tool) message.ApplyToolDelta(tool);
            if (chunk.FinishReason is { } finish) message.FinishReason = finish;
        }
        message.StopThinking();
        _messageRepo.Insert(new MessageRow(Guid.NewGuid().ToString("N"), conversationId,
            ChatMessage.RoleAssistant, message.FullContent, BuildMessageMeta(message),
            message.Timestamp.ToUnixTimeMilliseconds(), last.Id));
    }

    private static List<PreparedMessage> PrepareMessageSnapshot(IReadOnlyList<MessageRow> rows, string conversationId,
        ConversationSpendCalculator.Accumulator? spend = null, StreamRunRepository? streamRunRepo = null,
        string? projectFolder = null)
    {
        var prepared = new List<PreparedMessage>(rows.Count);
        var workspaceContext = PythonArtifactMarkdownRewriter.CreateWorkspaceContext(conversationId, projectFolder);
        IReadOnlyList<SourceReference>? lastKnownSources = null;

        // Every retry attempt carries a full copy of that answer's body, so a
        // message the user regenerated a few times can hold megabytes of meta —
        // measured at 7.6 MB of attempts against 3.1 MB of actual content on one
        // deepresearch answer. Materializing all of it on load is pure waste:
        // MessageViewModel.HasRetryBar gates the attempt switcher on
        // IsLatestAssistant, so no older message can ever display them.
        //
        // Parse them for the newest assistant row only. Nothing writes meta back
        // for older rows either — UpdatePersistedMessage runs on the user's own
        // message or on the assistant turn currently being generated — so the
        // rows we skip keep their stored history untouched.
        var latestAssistantIndex = -1;
        for (var i = rows.Count - 1; i >= 0; i--)
        {
            if (rows[i].Role == ChatMessage.RoleAssistant)
            {
                latestAssistantIndex = i;
                break;
            }
        }

        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            var split = ChatMessageText.SplitInlineThinking(row.Content);
            string? modelLabel = null, agentMessageId = null;
            string? routesModelKey = null;
            string? routesModelName = null;
            string? providerLabel = null;
            string? personaId = null;
            string? personaName = null;
            string? thinkingText = split.Thinking;
            Usage? usage = null;
            IReadOnlyList<SourceReference>? sources = null;
            IReadOnlyList<AttachmentChip>? attachments = null;
            IReadOnlyList<ArtifactRefChip>? artifactRefs = null;
            string? contentPartsJson = null;
            IReadOnlyList<MessageAttempt>? retryAttempts = null;
            IReadOnlyList<ToolCallDelta>? toolCalls = null;
            IReadOnlyList<ThinkingSegmentDelta>? thinkingSegments = null;
            var retryCurrent = 0;
            var wasStopped = false;
            string? finishReason = null;
            var contextTokens = 0;
            var contextWindow = 0;
            var compactionTokensBefore = 0;
            var compactionTokensAfter = 0;
            double? firstTokenSeconds = null;
            double? generationSeconds = null;
            string? compactionReason = null;
            ChatRequestError? requestError = null;
            JsonObject? serverSubagents = null;
            string? streamRunId = null;
            string? streamRunStatus = null;
            long streamRunStartedAt = 0;
            var streamRunIsRegen = false;
            var streamRunIsContinue = false;
            string? streamRunModelId = null;
            string? streamRunModelLabel = null;
            var isStopPending = false;
            if (!string.IsNullOrEmpty(row.Meta))
            {
                try
                {
                    using var doc = JsonDocument.Parse(row.Meta);
                    spend?.Add(doc.RootElement);
                    if (doc.RootElement.TryGetProperty("persona_id", out var roleId)) personaId = roleId.GetString();
                    if (doc.RootElement.TryGetProperty("persona_name", out var roleName)) personaName = roleName.GetString();
                    if (doc.RootElement.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                        modelLabel = m.GetString();
                    agentMessageId = ReadString(doc.RootElement, "agent_message_id");
                    routesModelKey = ReadString(doc.RootElement, "routed_model_key");
                    routesModelName = ReadString(doc.RootElement, "routed_model");
                    if (doc.RootElement.TryGetProperty("provider", out var p) && p.ValueKind == JsonValueKind.String)
                        providerLabel = p.GetString();
                    if (doc.RootElement.TryGetProperty("thinking", out var th) && th.ValueKind == JsonValueKind.String)
                    {
                        var thinking = th.GetString();
                        if (!string.IsNullOrWhiteSpace(thinking))
                            thinkingText = MergeThinking(thinking, thinkingText);
                    }
                    usage = ParseUsage(doc.RootElement, "response_stats");
                    sources = ParseSources(doc.RootElement);
                    if (doc.RootElement.TryGetProperty("subagents", out var sa))
                        serverSubagents = Core.Chat.ServerSubagents.Finish(JsonNode.Parse(sa.GetRawText())!.AsObject());
                    attachments = ParseAttachments(doc.RootElement);
                    artifactRefs = ParseArtifactRefs(doc.RootElement);
                    contentPartsJson = ParseContentPartsJson(doc.RootElement);
                    if (index == latestAssistantIndex)
                        (retryAttempts, retryCurrent) = ParseRetry(doc.RootElement);
                    toolCalls = ParseToolCalls(doc.RootElement);
                    thinkingSegments = ParseThinkingSegments(doc.RootElement);
                    (toolCalls, thinkingSegments) = InferMissingTimelineIndexes(toolCalls, thinkingSegments);
                    if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                        requestError = error.Deserialize<ChatRequestError>();
                    if (doc.RootElement.TryGetProperty("stream_run", out var sr) && sr.ValueKind == JsonValueKind.Object)
                    {
                        streamRunId = ReadString(sr, "id");
                        streamRunStatus = ReadString(sr, "status");
                        if (sr.TryGetProperty("started_at", out var saNode) && saNode.ValueKind == JsonValueKind.Number
                            && saNode.TryGetInt64(out var saVal))
                            streamRunStartedAt = saVal;
                        streamRunIsRegen = sr.TryGetProperty("regen", out var rgNode) && rgNode.ValueKind == JsonValueKind.True;
                        streamRunIsContinue = sr.TryGetProperty("continue", out var ctNode) && ctNode.ValueKind == JsonValueKind.True;
                        streamRunModelId = ReadString(sr, "model");
                        streamRunModelLabel = ReadString(sr, "model_label");
                    }
                    wasStopped = doc.RootElement.TryGetProperty("stopped", out var st)
                                 && st.ValueKind == JsonValueKind.True;
                    var isUnsettledOfficialRun = !string.IsNullOrWhiteSpace(streamRunId)
                        && string.Equals(streamRunStatus, "streaming", StringComparison.Ordinal);
                    if (doc.RootElement.TryGetProperty("streaming", out var streaming)
                        && streaming.ValueKind == JsonValueKind.True
                        && !isUnsettledOfficialRun)
                    {
                        wasStopped = true;
                        toolCalls = toolCalls?.Select(tool => tool.Status is "preparing" or "running"
                            ? tool with { Status = "cancelled" } : tool).ToArray();
                    }
                    if (isUnsettledOfficialRun)
                    {
                        wasStopped = false;
                        if ((streamRunIsRegen || streamRunIsContinue) && retryAttempts is { Count: >= 2 }
                            && retryCurrent == retryAttempts.Count - 1)
                        {
                            retryAttempts = retryAttempts.Take(retryAttempts.Count - 1).ToArray();
                            retryCurrent = retryAttempts.Count - 1;
                        }
                    }
                    retryAttempts = RestoreCurrentRetryAttemptState(
                        retryAttempts,
                        retryCurrent,
                        thinkingText,
                        thinkingSegments,
                        toolCalls);
                    finishReason = ReadString(doc.RootElement, "finish_reason");
                    contextTokens = ReadMetaInt(doc.RootElement, "context_tokens");
                    contextWindow = ReadMetaInt(doc.RootElement, "context_window");
                    compactionTokensBefore = ReadMetaInt(doc.RootElement, "compaction_tokens_before");
                    compactionTokensAfter = ReadMetaInt(doc.RootElement, "compaction_tokens_after");
                    compactionReason = ReadString(doc.RootElement, "compaction_reason");
                    (firstTokenSeconds, generationSeconds) = ParseTurnTiming(doc.RootElement);
                }
                catch (JsonException) { }
            }

            var visibleContent = split.Visible;
            if (!string.IsNullOrWhiteSpace(streamRunId)
                && string.Equals(streamRunStatus, "streaming", StringComparison.Ordinal)
                && streamRunRepo?.Get(streamRunId) is { } cp)
            {
                if (!string.IsNullOrEmpty(cp.Content))
                    visibleContent = cp.Content;
                if (!string.IsNullOrWhiteSpace(cp.Thinking))
                    thinkingText = cp.Thinking;
                if (!string.IsNullOrWhiteSpace(cp.ThinkingSegmentsJson))
                {
                    try
                    {
                        using var segDoc = JsonDocument.Parse("{\"thinking_segments\":" + cp.ThinkingSegmentsJson + "}");
                        var parsedSegs = ParseThinkingSegments(segDoc.RootElement);
                        if (parsedSegs is { Count: > 0 }) thinkingSegments = parsedSegs;
                    }
                    catch (JsonException) { }
                }
                if (!string.IsNullOrWhiteSpace(cp.ToolCallsJson))
                {
                    try
                    {
                        using var toolDoc = JsonDocument.Parse("{\"tool_calls\":" + cp.ToolCallsJson + "}");
                        var parsedTools = ParseToolCalls(toolDoc.RootElement);
                        if (parsedTools is { Count: > 0 }) toolCalls = parsedTools;
                    }
                    catch (JsonException) { }
                }
                if (!string.IsNullOrWhiteSpace(cp.SourcesJson))
                {
                    try
                    {
                        using var srcDoc = JsonDocument.Parse("{\"sources\":" + cp.SourcesJson + "}");
                        var parsedSources = ParseSources(srcDoc.RootElement);
                        if (parsedSources is { Count: > 0 }) sources = parsedSources;
                    }
                    catch (JsonException) { }
                }
                if (!string.IsNullOrWhiteSpace(cp.SubagentsJson))
                {
                    try
                    {
                        if (JsonNode.Parse(cp.SubagentsJson) is JsonObject saObj)
                            serverSubagents = Core.Chat.ServerSubagents.Finish(saObj);
                    }
                    catch (JsonException) { }
                }
                isStopPending = cp.StopRequested;
            }

            if (row.Role == ChatMessage.RoleAssistant && sources is { Count: > 0 })
                lastKnownSources = sources;
            else if (row.Role == ChatMessage.RoleAssistant
                     && sources is null
                     && lastKnownSources is { Count: > 0 }
                     && visibleContent.Contains("<ref", StringComparison.OrdinalIgnoreCase))
                sources = lastKnownSources;

            if (row.Role == ChatMessage.RoleAssistant)
            {
                var rewriteContexts = new List<PythonArtifactMarkdownRewriter.ArtifactContext>(
                    PythonArtifactMarkdownRewriter.CreateContexts(toolCalls));
                // Resolve inline BYOK generate_image links (![](generated-image-1.png))
                // to the real local attachment file so they render and can be zoomed.
                var imageContext = PythonArtifactMarkdownRewriter.CreateAttachmentContext(attachments);
                if (imageContext is not null)
                    rewriteContexts.Add(imageContext);
                if (workspaceContext is not null)
                    rewriteContexts.Add(workspaceContext);
                visibleContent = PythonArtifactMarkdownRewriter.Rewrite(visibleContent, rewriteContexts);
            }

            prepared.Add(new PreparedMessage(
                row.Id,
                row.Role,
                visibleContent,
                thinkingText,
                row.CreatedAt,
                modelLabel,
                providerLabel,
                usage,
                sources,
                attachments,
                contentPartsJson,
                retryAttempts,
                retryCurrent,
                toolCalls,
                thinkingSegments,
                wasStopped,
                contextTokens,
                contextWindow,
                compactionTokensBefore,
                compactionReason,
                compactionTokensAfter,
                firstTokenSeconds,
                generationSeconds,
                personaId,
                personaName,
                row.ParentId)
            {
                ArtifactRefs = artifactRefs, FinishReason = finishReason, Subagents = serverSubagents,
                RequestError = requestError, RoutesModelKey = routesModelKey, RoutesModelName = routesModelName,
                StreamRunId = streamRunId, StreamRunStatus = streamRunStatus, StreamRunStartedAt = streamRunStartedAt,
                StreamRunIsRegen = streamRunIsRegen, StreamRunIsContinue = streamRunIsContinue,
                AgentMessageId = agentMessageId, StreamRunModelId = streamRunModelId, StreamRunModelLabel = streamRunModelLabel,
                IsStopPending = isStopPending
            });
        }

        return prepared;
    }

    private static void ApplyBranchMetadata(List<PreparedMessage> active, IReadOnlyList<MessageRow> all)
    {
        var siblings = all
            .GroupBy(row => (row.ParentId, row.Role))
            .ToDictionary(group => group.Key, group => group.Select(row => row.Id).ToArray());
        for (var i = 0; i < active.Count; i++)
        {
            var message = active[i];
            if (!siblings.TryGetValue((message.ParentId, message.Role), out var ids) || ids.Length < 2) continue;
            active[i] = message with
            {
                BranchSiblingIds = ids,
                BranchIndex = Array.IndexOf(ids, message.Id)
            };
        }
    }

    private MessageViewModel CreateMessageViewModel(PreparedMessage prepared)
    {
        var vm = new MessageViewModel(prepared.Role, prepared.Content, DateTimeOffset.FromUnixTimeMilliseconds(prepared.CreatedAt))
        {
            MessageId = prepared.Id,
            ModelLabel = prepared.ModelLabel,
            AgentMessageId = prepared.AgentMessageId,
            RoutesModelKey = prepared.RoutesModelKey,
            RoutesModelName = prepared.RoutesModelName,
            ProviderLabel = prepared.ProviderLabel,
            PersonaId = prepared.PersonaId,
            PersonaName = prepared.PersonaName,
            PersonaAvatar = _personas?.Find(prepared.PersonaId)?.Avatar,
            Usage = prepared.Usage,
            Sources = prepared.Sources,
            ServerSubagents = prepared.Subagents,
            Attachments = prepared.Attachments,
            ArtifactRefs = prepared.ArtifactRefs,
            ContentPartsJson = prepared.ContentPartsJson,
            ParentMessageId = prepared.ParentId,
            RetryAttempts = prepared.RetryAttempts,
            RetryCurrentIndex = prepared.RetryCurrentIndex,
            WasStopped = prepared.WasStopped,
            FinishReason = prepared.FinishReason,
            ContextTokens = prepared.ContextTokens,
            ContextWindow = prepared.ContextWindow,
            CompactionTokensBefore = prepared.CompactionTokensBefore,
            CompactionReason = prepared.CompactionReason,
            CompactionTokensAfter = prepared.CompactionTokensAfter,
            AutoCollapseThinkingOnComplete = AutoCollapseThinking,
            StreamRunId = prepared.StreamRunId,
            StreamRunStatus = prepared.StreamRunStatus,
            StreamRunStartedAt = prepared.StreamRunStartedAt,
            StreamRunIsRegen = prepared.StreamRunIsRegen,
            StreamRunIsContinue = prepared.StreamRunIsContinue,
            StreamRunModelId = prepared.StreamRunModelId,
            StreamRunModelLabel = prepared.StreamRunModelLabel,
            IsStopPending = prepared.IsStopPending
        };
        vm.SetRequestError(prepared.RequestError);
        if (prepared.BranchSiblingIds is { Count: > 1 } branchIds)
            vm.SetBranchSiblings(branchIds, prepared.BranchIndex);
        if (prepared.ToolCalls is { Count: > 0 })
        {
            foreach (var toolCall in prepared.ToolCalls)
                vm.ApplyToolDelta(toolCall);
        }
        if (!string.IsNullOrWhiteSpace(prepared.Thinking))
        {
            vm.Thinking = prepared.Thinking;
            vm.ThinkingElapsedSeconds = 0;
            vm.IsThinkingActive = false;
            vm.RestoreThinkingSegments(prepared.ThinkingSegments is { Count: > 0 }
                ? prepared.ThinkingSegments
                : [new ThinkingSegmentDelta(prepared.Thinking, 0)]);
        }
        // 最后一步：ApplyToolDelta 会记首个输出，必须用落库的时序覆盖它。
        vm.RestoreTurnTiming(prepared.FirstTokenSeconds, prepared.GenerationSeconds);
        vm.VersionSelected += OnMessageVersionSelected;
        return vm;
    }

    private sealed record PreparedMessage(
        string Id,
        string Role,
        string Content,
        string? Thinking,
        long CreatedAt,
        string? ModelLabel,
        string? ProviderLabel,
        Usage? Usage,
        IReadOnlyList<SourceReference>? Sources,
        IReadOnlyList<AttachmentChip>? Attachments,
        string? ContentPartsJson,
        IReadOnlyList<MessageAttempt>? RetryAttempts,
        int RetryCurrentIndex,
        IReadOnlyList<ToolCallDelta>? ToolCalls,
        IReadOnlyList<ThinkingSegmentDelta>? ThinkingSegments,
        bool WasStopped,
        int ContextTokens = 0,
        int ContextWindow = 0,
        int CompactionTokensBefore = 0,
        string? CompactionReason = null,
        int CompactionTokensAfter = 0,
        double? FirstTokenSeconds = null,
        double? GenerationSeconds = null,
        string? PersonaId = null,
        string? PersonaName = null,
        string? ParentId = null,
        IReadOnlyList<string>? BranchSiblingIds = null,
        int BranchIndex = 0)
    {
        public IReadOnlyList<ArtifactRefChip>? ArtifactRefs { get; init; }
        public string? FinishReason { get; init; }
        public string? RoutesModelKey { get; init; }
        public string? RoutesModelName { get; init; }
        public ChatRequestError? RequestError { get; init; }
        public JsonObject? Subagents { get; init; }
        public string? StreamRunId { get; init; }
        public string? StreamRunStatus { get; init; }
        public long StreamRunStartedAt { get; init; }
        public bool StreamRunIsRegen { get; init; }
        public bool StreamRunIsContinue { get; init; }
        public string? StreamRunModelId { get; init; }
        public string? StreamRunModelLabel { get; init; }
        public string? AgentMessageId { get; init; }
        public bool IsStopPending { get; init; }
    }

    /// <summary>
    /// Materialize up to <paramref name="count"/> more of the history parked by
    /// <see cref="LoadConversationAsync"/>, prepending it to <see cref="Messages"/>
    /// in chronological order. Returns how many messages were actually inserted
    /// (0 once the whole conversation is loaded).
    /// </summary>
    /// <remarks>
    /// Callers own the scroll position. Prepending grows the scroll extent
    /// above the viewport, so without compensation the content the user is
    /// reading gets shoved down the screen by however tall the new messages
    /// turn out to be.
    /// </remarks>
    public int LoadOlderMessages(int count)
    {
        if (count <= 0 || _pendingOlderMessages.Count == 0) return 0;

        // Take from the tail: _pendingOlderMessages is chronological, so its
        // last entries are the ones immediately preceding Messages[0].
        var take = Math.Min(count, _pendingOlderMessages.Count);
        var start = _pendingOlderMessages.Count - take;
        var batch = new MessageViewModel[take];
        for (int i = 0; i < take; i++)
            batch[i] = CreateMessageViewModel(_pendingOlderMessages[start + i]);
        _messages.PrependRange(batch);
        _pendingOlderMessages.RemoveRange(start, take);

        ApplyTaskStates();
        RefreshDispatchCards();
        OnPropertyChanged(nameof(HasOlderMessages));
        return take;
    }

    public void AppendUserMessage(
        string text,
        IReadOnlyList<AttachmentChip>? attachments = null,
        string? contentPartsJson = null,
        IReadOnlyList<ArtifactRefChip>? artifactRefs = null)
    {
        EnsureConversationExists(text);
        if (CurrentMode.IsLocalAgent() && !Messages.Any(message => message.Role == ChatMessage.RoleUser)
            && !string.IsNullOrWhiteSpace(text) && _conversationRepo?.Get(ConversationId ?? "") is { Title: "无标题对话" } row)
        {
            ConversationTitle = ConversationTitleText.GenerateTitle(text);
            _conversationRepo.Rename(row.Id, ConversationTitle, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        var vm = new MessageViewModel(ChatMessage.RoleUser, text, DateTimeOffset.UtcNow)
        {
            Attachments = attachments,
            ArtifactRefs = artifactRefs,
            ContentPartsJson = contentPartsJson,
            ParentMessageId = Messages.LastOrDefault()?.MessageId
        };
        PersistMessage(vm);
        Messages.Add(vm);
        vm.VersionSelected += OnMessageVersionSelected;
        TouchConversation();
        RefreshSpend(ConversationId);
    }

    public MessageViewModel BeginAssistantMessage()
    {
        EnsureConversationExists();
        var vm = new MessageViewModel(ChatMessage.RoleAssistant, string.Empty, DateTimeOffset.UtcNow)
        {
            ParentMessageId = Messages.LastOrDefault()?.MessageId,
            IsStreaming = true,
            ModelLabel = MessageModelLabel(ActiveProvider, ActiveModel),
            ProviderLabel = ActiveProvider?.DisplayName,
            PersonaId = IsRoleChat ? ActivePersonaId : null,
            PersonaName = IsRoleChat ? ActivePersona?.Name : null,
            PersonaAvatar = IsRoleChat ? ActivePersona?.Avatar : null,
            AutoCollapseThinkingOnComplete = AutoCollapseThinking
        };
        vm.StartPending(IsRoutesModel(ActiveModel));
        vm.VersionSelected += OnMessageVersionSelected;
        Messages.Add(vm);
        return vm;
    }

    public async Task FinalizeAssistantMessageAsync(string conversationId, MessageViewModel vm, bool isRegeneration = false)
    {
        vm.StopPending();
        vm.CompleteStreaming();
        vm.IsStreaming = false;
        vm.StopThinking();
        if (!isRegeneration && ConversationId == conversationId) AttachTransientMessage(vm);
        await SaveInProgressMessageAsync(conversationId, vm);
        TouchConversation(conversationId);
        if (!isRegeneration) RefreshSpend(conversationId);
    }

    internal Task<bool> MarkCloudReplyStartedAsync(string conversationId) => TrySaveAsync(() =>
    {
        if (_conversationRepo is not null
            && !_conversationRepo.TouchActive(conversationId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            throw new InvalidOperationException("对话已不存在，无法重试。");
        return Task.CompletedTask;
    });

    public void DetachTransientMessage(MessageViewModel vm)
    {
        Messages.Remove(vm);
    }

    public void AttachTransientMessage(MessageViewModel vm)
    {
        if (Messages.Contains(vm)) return;

        // A regenerated message already exists in the store, so loading the
        // conversation on the way back rebuilt it from the row — which still holds
        // the attempt being replaced. The streaming instance is the live one; it
        // takes that copy's place instead of appearing next to it.
        if (!string.IsNullOrWhiteSpace(vm.MessageId))
        {
            var stale = Messages.FirstOrDefault(m =>
                string.Equals(m.MessageId, vm.MessageId, StringComparison.Ordinal));
            if (stale is not null)
            {
                var at = Messages.IndexOf(stale);
                Messages.RemoveAt(at);
                Messages.Insert(at, vm);
                return;
            }
        }

        Messages.Add(vm);
    }

    public void ApplyExternalConversationTitle(string conversationId, string title)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(title))
            return;

        var updatedAt = DateTimeOffset.UtcNow;
        if (_conversationRepo?.Get(conversationId) is { } row)
            updatedAt = DateTimeOffset.FromUnixTimeMilliseconds(row.UpdatedAt);

        if (ConversationId == conversationId)
            ConversationTitle = title;

        var existingRow = _conversationRepo?.Get(conversationId);
        var providerId = existingRow?.ProviderId;
        ConversationTouched?.Invoke(this, new ConversationTouchedEventArgs(
            conversationId, title, updatedAt, providerId,
            _personas?.Find(existingRow?.PersonaId)?.Name));
    }

    private void PersistMessage(MessageViewModel vm)
    {
        if (string.IsNullOrEmpty(ConversationId)) return;
        PersistMessage(vm, ConversationId!);
    }

    private void PersistMessage(MessageViewModel vm, string conversationId)
    {
        if (_messageRepo is null || string.IsNullOrEmpty(conversationId)) return;
        if (!string.IsNullOrWhiteSpace(vm.MessageId))
        {
            UpdatePersistedMessage(vm, conversationId);
            return;
        }
        SyncMessageTaskStates(vm, conversationId);
        if (vm.ParentMessageId is { } parentId
            && _unsavedMessages.GetValueOrDefault(parentId) is { InitialRow: not null })
            QueueMessageWrite(conversationId, () =>
            {
                if (_unsavedMessages.GetValueOrDefault(parentId) is { InitialRow: not null } pending)
                    WriteMessage(parentId, pending);
            }).GetAwaiter().GetResult();
        var meta = BuildMessageMeta(vm);
        var id = Guid.NewGuid().ToString("N");
        vm.ParentMessageId = _messageRepo.Insert(new MessageRow(
            Id: id,
            ConversationId: conversationId,
            Role: vm.Role,
            // FullContent, not Content: after a turn ends the pacer keeps
            // revealing the tail for a moment, and Content is behind it.
            Content: vm.FullContent,
            Meta: meta,
            CreatedAt: vm.Timestamp.ToUnixTimeMilliseconds(),
            ParentId: vm.ParentMessageId));
        vm.MessageId = id;
        var siblings = _messageRepo.ListSiblings(conversationId, vm.ParentMessageId, vm.Role);
        if (siblings.Count > 1)
            vm.SetBranchSiblings(siblings.Select(message => message.Id).ToArray(),
                siblings.ToList().FindIndex(message => message.Id == id));
    }

    public void UpdatePersistedMessage(MessageViewModel vm, string? conversationId = null)
    {
        if (_messageRepo is null || string.IsNullOrWhiteSpace(vm.MessageId)) return;
        var targetConversation = conversationId ?? ConversationId;
        if (string.IsNullOrEmpty(targetConversation)) return;
        SyncMessageTaskStates(vm, targetConversation);
        QueueMessageWrite(vm.MessageId, CapturePersistenceSnapshot(vm) with { ConversationId = targetConversation })
            .GetAwaiter().GetResult();
    }

    public Task SaveInProgressMessageAsync(string conversationId, MessageViewModel vm)
    {
        if (_messageRepo is null || string.IsNullOrEmpty(conversationId)) return Task.CompletedTask;
        SyncMessageTaskStates(vm, conversationId);
        var snapshot = CapturePersistenceSnapshot(vm) with { ConversationId = conversationId };
        if (string.IsNullOrWhiteSpace(vm.MessageId))
        {
            var id = Guid.NewGuid().ToString("N");
            vm.MessageId = id;
            snapshot = snapshot with
            {
                InitialRow = new MessageRow(id, conversationId, vm.Role, string.Empty,
                    null, vm.Timestamp.ToUnixTimeMilliseconds(), vm.ParentMessageId)
            };
        }
        return QueueMessageWrite(vm.MessageId, snapshot);
    }

    /// <summary>
    /// 把服务端工具的新结果写进消息。同一次调用的后一张卡片会取代前一张，其他客户端同步后也会看到。
    /// 若请求在途时已切换对话（原 MessageViewModel 已释放），直接更新数据库原记录并同步重试版本。
    /// </summary>
    public async Task SaveToolResultAsync(string conversationId, MessageViewModel message, string html)
    {
        if (message.AppendToolResult(html))
        {
            await SaveInProgressMessageAsync(conversationId, message);
            TouchConversation(conversationId);
            return;
        }
        if (_messageRepo is null || string.IsNullOrWhiteSpace(message.MessageId)) return;
        var messageId = message.MessageId;
        await QueueMessageWrite(conversationId, () =>
        {
            var row = _messageRepo.Get(messageId);
            if (row is null || !string.Equals(row.ConversationId, conversationId, StringComparison.Ordinal)) return;
            var nextContent = row.Content + "\n\n" + html;
            var nextMeta = AppendToolResultToRetryMeta(row.Meta, html);
            _messageRepo.Update(messageId, nextContent, nextMeta);
        });
        TouchConversation(conversationId);
    }

    /// <summary>
    /// Mark a user-requested compaction where it actually happened.
    ///
    /// An automatic compaction arrives mid-turn and is recorded on the message being
    /// streamed. A manual one has no turn to ride on, so nothing was writing it down
    /// at all: the gauge held it, and the gauge is rebuilt empty on every load — which
    /// is why reopening the conversation restored the pre-compaction reading from the
    /// last turn as if nothing had been cut.
    ///
    /// It lands on the newest assistant message, the last thing the model wrote before
    /// its history was summarized. The marker is saved with the message, including
    /// a turn that is still streaming.
    /// </summary>
    public void NoteManualCompaction(ContextGaugeViewModel.CompactionSizes sizes)
    {
        if (sizes.TokensBefore <= 0) return;

        var target = Messages.LastOrDefault(m =>
            string.Equals(m.Role, ChatMessage.RoleAssistant, StringComparison.OrdinalIgnoreCase));
        if (target is null) return;

        target.NoteCompaction(
            sizes.TokensBefore,
            sizes.TokensAfter,
            MessageViewModel.ManualCompactionReason);
        if (string.IsNullOrWhiteSpace(target.MessageId)) return;

        UpdatePersistedMessage(target);
        // Cloud sync picks work up by updated_at, and updating a message row alone
        // does not move it.
        TouchConversation();
    }

    private static string BuildMessageMeta(MessageViewModel vm)
        => BuildMessageMeta(CapturePersistenceSnapshot(vm));

    private static JsonObject BuildUsageJson(Usage usage)
    {
        var obj = new JsonObject();
        if (usage.PromptTokens is { } prompt) obj["promptTokens"] = prompt;
        if (usage.CompletionTokens is { } completion)
        {
            obj["completionTokens"] = completion;
            obj["answerTokens"] = completion;
        }
        if (usage.TotalTokens is { } total) obj["totalTokens"] = total;
        if (usage.CacheReadTokens is { } cacheRead) obj["cacheReadTokens"] = cacheRead;
        if (usage.TokensPerSecond is { } tps) obj["tokensPerSecond"] = tps;
        // A snapshot, not a reference: prices change, models get deleted, providers
        // get swapped. What this turn actually cost has to survive all three, so it
        // is written once here and never recomputed from the current price table.
        if (usage.CostUsd is { } cost) obj["costUsd"] = cost;
        return obj;
    }

    /// <summary>把首字延迟/生成耗时写成毫秒整数；两者都缺失时返回 null，不落库空对象。</summary>
    private static JsonObject? BuildTurnTimingJson(double? firstTokenSeconds, double? generationSeconds)
    {
        if (firstTokenSeconds is null && generationSeconds is null) return null;
        var timing = new JsonObject();
        if (firstTokenSeconds is { } firstToken)
            timing["first_token_ms"] = (long)Math.Round(firstToken * 1000);
        if (generationSeconds is { } generation)
            timing["generated_ms"] = (long)Math.Round(generation * 1000);
        return timing;
    }

    private static JsonArray BuildSourcesJson(IReadOnlyList<SourceReference> sources) =>
        new(sources
            .Select(s => new JsonObject
            {
                ["id"] = s.Id,
                ["title"] = s.Title,
                ["url"] = s.Url
            })
            .Cast<JsonNode?>()
            .ToArray());

    private static JsonObject BuildRetryAttemptJson(MessageAttempt attempt)
    {
        var result = new JsonObject
        {
            ["content"] = attempt.Content,
            ["model_label"] = attempt.ModelLabel,
            ["persona_id"] = attempt.PersonaId,
            ["persona_name"] = attempt.PersonaName,
            ["response_stats"] = attempt.Usage is null ? (JsonNode?)null : BuildUsageJson(attempt.Usage),
            ["sources"] = attempt.Sources is null ? (JsonNode?)null : BuildSourcesJson(attempt.Sources),
            ["stopped"] = attempt.WasStopped ? true : (JsonNode?)null
        };
        if (!string.IsNullOrWhiteSpace(attempt.RoutesModelKey)) result["routed_model_key"] = attempt.RoutesModelKey;
        if (!string.IsNullOrWhiteSpace(attempt.RoutesModelName)) result["routed_model"] = attempt.RoutesModelName;
        if (attempt.Subagents is not null) result["subagents"] = attempt.Subagents.DeepClone();
        if (attempt.Error is not null) result["error"] = JsonSerializer.SerializeToNode(attempt.Error, MessageMetaJson);
        if (attempt.FinishReason is { Length: > 0 } finish && finish != "stop")
            result["finish_reason"] = finish;
        if (BuildTurnTimingJson(attempt.FirstTokenSeconds, attempt.GenerationSeconds) is { } timing)
            result["turn_timing"] = timing;
        if (!string.IsNullOrWhiteSpace(attempt.Thinking))
            result["thinking"] = attempt.Thinking;
        if (attempt.ToolCalls is { Count: > 0 })
            result["tool_calls"] = BuildToolCallsJson(attempt.ToolCalls);
        if (attempt.ThinkingSegments is { Count: > 0 })
        {
            result["thinking_segments"] = new JsonArray(attempt.ThinkingSegments
                .Where(segment => !string.IsNullOrWhiteSpace(segment.Source))
                .Select(segment => new JsonObject
                {
                    ["source"] = segment.Source,
                    ["content_offset"] = segment.ContentOffset,
                    ["timeline_index"] = segment.TimelineIndex,
                    ["elapsed_seconds"] = segment.ElapsedSeconds
                })
                .Cast<JsonNode?>()
                .ToArray());
        }
        return result;
    }

    private static JsonArray BuildToolCallsJson(IReadOnlyList<ToolCallDelta> tools) =>
        new(tools.Select(tool =>
        {
            var json = new JsonObject
            {
                ["id"] = tool.Id,
                ["name"] = tool.Name,
                ["status"] = tool.Status,
                ["label"] = tool.Label,
                ["summary"] = tool.Summary,
                ["detail"] = tool.Detail,
                ["arguments_json"] = tool.ArgumentsJson,
                ["result_preview_json"] = tool.ResultPreviewJson,
                ["provider"] = tool.Provider,
                ["content_offset"] = tool.ContentOffset,
                ["timeline_index"] = tool.TimelineIndex,
                ["background_task_id"] = tool.BackgroundTaskId,
                ["task_state"] = tool.TaskState
            };
            if (tool.Origin == ToolCallOrigin.Arguments) json["origin"] = "arguments";
            return (JsonNode)json;
        }).ToArray());

    private void EnsureConversationExists(string? firstUserText = null)
    {
        if (_conversationRepo is null || string.IsNullOrEmpty(ConversationId)) return;
        if (_conversationRepo.Get(ConversationId!) is not null) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var title = ConversationTitleText.GenerateTitle(firstUserText);
        // Picked while the draft was on another model or persona, and no use here.
        if (!CurrentMode.IsLocalAgent() || IsAtmosphereMode) ActiveProjectId = null;
        _conversationRepo.Upsert(new ConversationRow(
            Id: ConversationId!,
            Title: title,
            ModelId: ActiveModel?.Id,
            ProviderId: ActiveProvider?.Id,
            CreatedAt: now,
            UpdatedAt: now,
            Pinned: false,
            DeletedAt: null,
            SystemPrompt: ConversationSystemPrompt,
            PersonaId: IsExternalAgent ? null : ActivePersonaId,
            SystemPromptMode: SystemPromptMode == "append" ? "append" : null)
        {
            RoleContextJson = RoleJson.Serialize(RoleContext),
            ProjectId = ActiveProjectId
        });
        ConversationTitle = title;
        ConversationTouched?.Invoke(this, new ConversationTouchedEventArgs(
            ConversationId!, title, DateTimeOffset.FromUnixTimeMilliseconds(now), ActiveProvider?.Id,
            IsExternalAgent ? ActiveProvider?.DisplayName : ActivePersona?.Name));
    }

    private void TouchConversation()
    {
        if (_conversationRepo is null || string.IsNullOrEmpty(ConversationId)) return;
        var existing = _conversationRepo.Get(ConversationId!);
        if (existing is null) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var firstUser = Messages.FirstOrDefault(m => m.Role == ChatMessage.RoleUser);
        var title = !string.IsNullOrWhiteSpace(existing.Title) && existing.Title != "新对话"
            ? existing.Title
            : ConversationTitleText.GenerateTitle(firstUser?.Content);
        _conversationRepo.Upsert(existing with
        {
            Title = title,
            UpdatedAt = now,
            ModelId = ActiveModel?.Id,
            ProviderId = ActiveProvider?.Id
        });
        ConversationTitle = title;
        ConversationTouched?.Invoke(this, new ConversationTouchedEventArgs(
            ConversationId!, title, DateTimeOffset.FromUnixTimeMilliseconds(now), ActiveProvider?.Id,
            IsExternalAgent ? ActiveProvider?.DisplayName : ActivePersona?.Name));
    }

    private void TouchConversation(string conversationId)
    {
        if (_conversationRepo is null || string.IsNullOrEmpty(conversationId)) return;
        var existing = _conversationRepo.Get(conversationId);
        if (existing is null || existing.DeletedAt is not null) return;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var title = string.IsNullOrWhiteSpace(existing.Title) ? "无标题对话" : existing.Title;
        if (!_conversationRepo.TouchActive(conversationId, now)) return;

        if (ConversationId == conversationId)
            ConversationTitle = title;

        ConversationTouched?.Invoke(this, new ConversationTouchedEventArgs(
            conversationId, title, DateTimeOffset.FromUnixTimeMilliseconds(now), existing.ProviderId,
            _personas?.Find(existing.PersonaId)?.Name));
    }

    private void RestoreActiveModel(ConversationRow row)
    {
        if (HasSavedModel(row))
        {
            if (!SetActiveByIds(row.ProviderId, row.ModelId, ignoreConversationBoundary: true))
            {
                ActiveProvider = null;
                ActiveModel = null;
            }
            return;
        }

        TryAutoPickActive();
    }

    private void RefreshActiveModelAfterProviderChange()
    {
        try
        {
            if (TryRestoreActiveModelForCurrentConversation()) return;

            if (_startupModelPending && ConversationId is null && ResolveStartupModel() is { } startup)
            {
                _startupModelPending = false;
                DiagnosticLog.Write("startup", $"preferred model resolved kind={startup.Provider.Kind}");
                SetActive(startup.Provider, startup.Model);
                return;
            }

            if (IsStartupChatPending)
            {
                // External agent probes also raise Changed before the account refresh finishes.
                if (_providers.GetById(MolaGptProviderIds.Proxy) is not { } proxy) return;
                if (AccountProvidersAllowed && proxy.Models.Count > 0)
                {
                    _startupModelPending = false;
                    DiagnosticLog.Write("startup", "selected first chat model");
                    SetActive(proxy, proxy.Models[0]);
                    return;
                }
                DiagnosticLog.Write("startup", $"chat fallback allowed={AccountProvidersAllowed} models={proxy.Models.Count}");
            }

            if (ActiveProvider is { } activeProvider && ActiveModel is { } activeModel
                && _providers.FindModel(activeProvider.Id, activeModel.Id) is { } current
                && CanSwitchToProvider(current.Provider))
            {
                SetActive(current.Provider, current.Model);
                return;
            }

            ActiveProvider = null;
            ActiveModel = null;
            TryAutoPickActive();
        }
        finally
        {
            if (ActiveProvider is ExternalAgentProvider)
            {
                OnPropertyChanged(nameof(CanBranch));
                UpdateLatestAssistantFlags();
                AgentCapabilitiesChanged?.Invoke();
            }
        }
    }

    private bool TryRestoreActiveModelForCurrentConversation()
    {
        if (_conversationRepo is null || string.IsNullOrWhiteSpace(ConversationId))
            return false;

        var row = _conversationRepo.Get(ConversationId);
        if (row is null) return false;
        if (!HasSavedModel(row)) return false;
        if (SetActiveByIds(row.ProviderId, row.ModelId, ignoreConversationBoundary: true)) return true;

        ActiveProvider = null;
        ActiveModel = null;
        return true;
    }

    private static bool HasSavedModel(ConversationRow row) =>
        !string.IsNullOrWhiteSpace(row.ProviderId)
        && !string.IsNullOrWhiteSpace(row.ModelId);

    private void UpdateLatestAssistantFlags()
    {
        var latest = Messages.LastOrDefault(message => message.Role == ChatMessage.RoleAssistant);

        var users = 0;
        var firstOnly = ActiveProvider is ExternalAgentProvider { Features.RetryAfterFirst: false };
        foreach (var message in Messages)
        {
            message.HasPreviousUser = users != 0;
            message.RetryAvailable = !firstOnly || (_pendingOlderMessages.Count == 0 && users == 1);
            message.IsLatestAssistant = ReferenceEquals(message, latest);
            if (message.Role == ChatMessage.RoleUser) users++;
        }

        if (ReferenceEquals(LatestAssistant, latest)) return;
        LatestAssistant = latest;
        OnPropertyChanged(nameof(LatestAssistant));
    }

    private static IReadOnlyList<SourceReference>? ParseSources(JsonElement root)
    {
        if (!root.TryGetProperty("sources", out var node) || node.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<SourceReference>();
        var fallbackId = 1;
        foreach (var item in node.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = item.TryGetProperty("id", out var idNode)
                     && idNode.ValueKind == JsonValueKind.Number
                     && idNode.TryGetInt32(out var parsedId)
                ? parsedId
                : fallbackId;
            var title = item.TryGetProperty("title", out var titleNode) && titleNode.ValueKind == JsonValueKind.String
                ? titleNode.GetString() ?? string.Empty
                : string.Empty;
            var url = item.TryGetProperty("url", out var urlNode) && urlNode.ValueKind == JsonValueKind.String
                ? urlNode.GetString() ?? string.Empty
                : string.Empty;
            list.Add(new SourceReference(id, title, url));
            fallbackId++;
        }

        return list.Count == 0 ? null : list;
    }

    private static IReadOnlyList<ArtifactRefChip>? ParseArtifactRefs(JsonElement root)
    {
        if (!root.TryGetProperty("artifact_refs", out var node) || node.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<ArtifactRefChip>();
        foreach (var item in node.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var title = ReadOptionalString(item, "title");
            if (string.IsNullOrWhiteSpace(title)) continue;
            list.Add(new ArtifactRefChip(
                title!,
                ReadOptionalString(item, "kind") ?? string.Empty,
                ReadMetaInt(item, "version"),
                ReadMetaInt(item, "versions")));
        }

        return list.Count == 0 ? null : list;
    }

    private static IReadOnlyList<AttachmentChip>? ParseAttachments(JsonElement root)
    {
        if (!root.TryGetProperty("attachments", out var node) || node.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<AttachmentChip>();
        foreach (var item in node.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var filename = item.TryGetProperty("filename", out var filenameNode)
                           && filenameNode.ValueKind == JsonValueKind.String
                ? filenameNode.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(filename)) continue;
            var label = item.TryGetProperty("label", out var labelNode)
                        && labelNode.ValueKind == JsonValueKind.String
                ? labelNode.GetString()
                : null;
            var thumbnailUrl = item.TryGetProperty("thumbnailUrl", out var thumbNode)
                               && thumbNode.ValueKind == JsonValueKind.String
                ? thumbNode.GetString()
                : null;
            var localName = item.TryGetProperty("localName", out var localNode)
                            && localNode.ValueKind == JsonValueKind.String
                ? localNode.GetString()
                : null;
            var mime = item.TryGetProperty("mime", out var mimeNode)
                       && mimeNode.ValueKind == JsonValueKind.String
                ? mimeNode.GetString()
                : null;
            var kind = item.TryGetProperty("kind", out var kindNode) && kindNode.ValueKind == JsonValueKind.String
                ? kindNode.GetString() switch
                {
                    "image" => AttachmentKind.Image,
                    "file" => AttachmentKind.File,
                    _ => (AttachmentKind?)null
                }
                : null;
            list.Add(new AttachmentChip(filename!, string.IsNullOrWhiteSpace(label) ? "附件" : label!, thumbnailUrl)
            {
                LocalName = localName,
                MimeType = mime,
                Kind = kind,
                WorkspacePath = ReadOptionalString(item, "workspacePath"),
                ExtractedTextPath = ReadOptionalString(item, "textPath")
            });
        }

        return list.Count == 0 ? null : list;
    }

    private static string? ReadOptionalString(JsonElement owner, string propertyName) =>
        owner.TryGetProperty(propertyName, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;

    private static string? ParseContentPartsJson(JsonElement root)
    {
        if (!root.TryGetProperty("content_parts", out var node) || node.ValueKind != JsonValueKind.Array)
            return null;
        return node.GetRawText();
    }

    private static string? ParseJsonObjectProperty(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var node) || node.ValueKind != JsonValueKind.Object)
            return null;
        return node.GetRawText();
    }

    private static JsonNode? ParseJsonObjectNode(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json) is JsonObject obj ? obj : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int ReadMetaInt(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var node)
        && node.ValueKind == JsonValueKind.Number
        && node.TryGetInt32(out var value)
            ? value
            : 0;

    /// <summary>
    /// Put the gauge back to where the last turn left it.
    ///
    /// Walks backwards to the newest turn that recorded a reading. A turn that also
    /// compacted is deliberately skipped rather than used: its reading describes the
    /// context <em>before</em> the cut, and restoring that would show a nearly full
    /// ring over a history that was just summarized down. The agent applies the same
    /// rule to its own reporting — there is no honest number again until the model
    /// replies once more.
    /// </summary>
    private void RestoreContextGauge(IReadOnlyList<PreparedMessage> messages)
    {
        var restore = SelectContextRestore(messages
            .Select(m => new ContextRestoreCandidate(
                m.Role == ChatMessage.RoleAssistant,
                m.ContextTokens,
                m.ContextWindow,
                m.CompactionTokensBefore))
            .ToList());

        if (restore.CompactedBefore > 0)
        {
            // Known to have compacted, size unknown. Surfacing that is the point:
            // it is why the ring is blank.
            ContextGauge.ContextWindow = restore.Window;
            ContextGauge.LastCompactionTokensBefore = restore.CompactedBefore;
        }
        else if (restore.Tokens > 0)
        {
            ContextGauge.Apply(new ContextUsageDelta(restore.Tokens, restore.Window));
        }
    }

    internal readonly record struct ContextRestoreCandidate(
        bool IsAssistant,
        int Tokens,
        int Window,
        int CompactedBefore);

    internal readonly record struct ContextRestore(int Tokens, int Window, int CompactedBefore);

    /// <summary>The decision half of <see cref="RestoreContextGauge"/>, separated so
    /// the compaction rule can be pinned without standing up a repository.</summary>
    internal static ContextRestore SelectContextRestore(IReadOnlyList<ContextRestoreCandidate> turns)
    {
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var turn = turns[i];
            if (!turn.IsAssistant) continue;
            if (turn.CompactedBefore > 0) return new ContextRestore(0, turn.Window, turn.CompactedBefore);
            if (turn.Tokens > 0 && turn.Window > 0) return new ContextRestore(turn.Tokens, turn.Window, 0);
        }
        return default;
    }

    private static Usage? ParseUsage(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var node) || node.ValueKind != JsonValueKind.Object)
            return null;

        var prompt = ReadInt(node, "promptTokens") ?? ReadInt(node, "prompt_tokens");
        var completion = ReadInt(node, "completionTokens") ?? ReadInt(node, "completion_tokens") ?? ReadInt(node, "answerTokens");
        var total = ReadInt(node, "totalTokens") ?? ReadInt(node, "total_tokens");
        var cacheRead = ReadInt(node, "cacheReadTokens") ?? ReadInt(node, "cache_read_tokens");
        var tokensPerSecond = ReadDouble(node, "tokensPerSecond") ?? ReadDouble(node, "tokens_per_second");
        var costUsd = ReadDouble(node, "costUsd") ?? ReadDouble(node, "cost_usd");
        return prompt is null && completion is null && total is null && cacheRead is null
               && tokensPerSecond is null && costUsd is null
            ? null
            : new Usage(prompt, completion, total, cacheRead, tokensPerSecond, costUsd);
    }

    /// <summary>读取 <c>turn_timing</c> 里的毫秒打点，换算回秒；缺失时为 null。</summary>
    private static (double? FirstTokenSeconds, double? GenerationSeconds) ParseTurnTiming(JsonElement root)
    {
        if (!root.TryGetProperty("turn_timing", out var timing) || timing.ValueKind != JsonValueKind.Object)
            return (null, null);
        var firstTokenMs = ReadInt(timing, "first_token_ms");
        var generatedMs = ReadInt(timing, "generated_ms");
        return (firstTokenMs is { } latency ? latency / 1000d : null,
                generatedMs is { } generation ? generation / 1000d : null);
    }

    private static (IReadOnlyList<MessageAttempt>? Attempts, int Current) ParseRetry(JsonElement root)
    {
        if (!root.TryGetProperty("retry", out var retry) || retry.ValueKind != JsonValueKind.Object)
            return (null, 0);
        if (!retry.TryGetProperty("attempts", out var attemptsNode) || attemptsNode.ValueKind != JsonValueKind.Array)
            return (null, 0);

        var attempts = new List<MessageAttempt>();
        foreach (var item in attemptsNode.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var legacySplit = ChatMessageText.SplitInlineThinking(item.GetString());
                attempts.Add(new MessageAttempt(
                    legacySplit.Visible,
                    null,
                    null,
                    null,
                    Thinking: legacySplit.Thinking));
                continue;
            }
            if (item.ValueKind != JsonValueKind.Object) continue;
            var content = item.TryGetProperty("content", out var contentNode) && contentNode.ValueKind == JsonValueKind.String
                ? contentNode.GetString() ?? string.Empty
                : string.Empty;
            var modelLabel = item.TryGetProperty("model_label", out var modelNode) && modelNode.ValueKind == JsonValueKind.String
                ? modelNode.GetString()
                : null;
            var split = ChatMessageText.SplitInlineThinking(content);
            var thinking = ReadString(item, "thinking");
            if (!string.IsNullOrWhiteSpace(split.Thinking))
                thinking = string.IsNullOrWhiteSpace(thinking) ? split.Thinking : MergeThinking(thinking, split.Thinking);
            var toolCalls = ParseToolCalls(item);
            var thinkingSegments = ParseThinkingSegments(item);
            (toolCalls, thinkingSegments) = InferMissingTimelineIndexes(toolCalls, thinkingSegments);
            var (firstTokenSeconds, generationSeconds) = ParseTurnTiming(item);
            attempts.Add(new MessageAttempt(
                split.Visible,
                modelLabel,
                ParseUsage(item, "response_stats"),
                ParseSources(item),
                item.TryGetProperty("stopped", out var stoppedNode) && stoppedNode.ValueKind == JsonValueKind.True,
                thinking,
                thinkingSegments,
                toolCalls,
                firstTokenSeconds,
                generationSeconds,
                item.TryGetProperty("persona_id", out var personaId) && personaId.ValueKind == JsonValueKind.String ? personaId.GetString() : null,
                item.TryGetProperty("persona_name", out var personaName) && personaName.ValueKind == JsonValueKind.String ? personaName.GetString() : null,
                ReadString(item, "finish_reason"),
                item.TryGetProperty("subagents", out var sa) ? Core.Chat.ServerSubagents.Finish(JsonNode.Parse(sa.GetRawText())!.AsObject()) : null,
                item.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                    ? error.Deserialize<ChatRequestError>() : null,
                RoutesModelKey: ReadString(item, "routed_model_key"),
                RoutesModelName: ReadString(item, "routed_model")));
        }

        var current = ReadInt(retry, "current") ?? Math.Max(0, attempts.Count - 1);
        current = Math.Max(0, Math.Min(current, Math.Max(0, attempts.Count - 1)));
        return attempts.Count == 0 ? (null, 0) : (attempts, current);
    }

    private static IReadOnlyList<MessageAttempt>? RestoreCurrentRetryAttemptState(
        IReadOnlyList<MessageAttempt>? attempts,
        int current,
        string? thinking,
        IReadOnlyList<ThinkingSegmentDelta>? thinkingSegments,
        IReadOnlyList<ToolCallDelta>? toolCalls)
    {
        if (attempts is not { Count: > 0 } || current < 0 || current >= attempts.Count)
            return attempts;

        var restored = attempts.ToList();
        var attempt = restored[current];
        restored[current] = attempt with
        {
            Thinking = !string.IsNullOrWhiteSpace(thinking) ? thinking : attempt.Thinking,
            ThinkingSegments = thinkingSegments is { Count: > 0 } ? thinkingSegments : attempt.ThinkingSegments,
            ToolCalls = toolCalls is { Count: > 0 } ? toolCalls : attempt.ToolCalls
        };
        return restored;
    }

    private static IReadOnlyList<ToolCallDelta>? ParseToolCalls(JsonElement root)
    {
        if (!root.TryGetProperty("tool_calls", out var node) || node.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<ToolCallDelta>();
        var fallbackIndex = 1;
        foreach (var item in node.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = ReadString(item, "name");
            var label = ReadString(item, "label");
            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(label)) continue;
            name = RestoreToolName(name, label);
            var id = ReadString(item, "id");
            if (string.IsNullOrWhiteSpace(id))
                id = $"restored-tool-{fallbackIndex}";

            list.Add(new ToolCallDelta(
                id!,
                name,
                ReadString(item, "status") ?? "completed",
                label,
                ReadString(item, "summary"),
                ReadString(item, "detail"),
                ReadString(item, "arguments_json") ?? ReadString(item, "argumentsJson"),
                ReadString(item, "result_preview_json") ?? ReadString(item, "resultPreviewJson"),
                ReadString(item, "provider"),
                ReadInt(item, "content_offset") ?? ReadInt(item, "contentOffset"),
                ReadInt(item, "timeline_index") ?? ReadInt(item, "timelineIndex"),
                ReadString(item, "background_task_id"),
                ReadString(item, "task_state"),
                Origin: ReadString(item, "origin") == "arguments" ? ToolCallOrigin.Arguments : ToolCallOrigin.Execution));
            fallbackIndex++;
        }

        return list.Count == 0 ? null : list;
    }

    private static string RestoreToolName(string? name, string? label)
    {
        if (!string.IsNullOrWhiteSpace(name)) return name;
        return label switch
        {
            "联网搜索" => "search_web",
            "网页阅读" => "web_fetch",
            "Python" => "execute_python_code",
            "读取文件" => "read_file",
            "查找文件" => "glob_files",
            "搜索内容" => "grep_files",
            "查看图片" => "view_image",
            "图片分析" => "analyze_image",
            "生成图片" => "generate_image",
            _ => string.Empty
        };
    }

    private static IReadOnlyList<ThinkingSegmentDelta>? ParseThinkingSegments(JsonElement root)
    {
        if (!root.TryGetProperty("thinking_segments", out var node) || node.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<ThinkingSegmentDelta>();
        foreach (var item in node.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var source = ReadString(item, "source");
            if (string.IsNullOrWhiteSpace(source)) continue;
            list.Add(new ThinkingSegmentDelta(
                source!,
                ReadInt(item, "content_offset") ?? ReadInt(item, "contentOffset") ?? 0,
                ReadDouble(item, "elapsed_seconds") ?? ReadDouble(item, "elapsedSeconds") ?? 0,
                ReadInt(item, "timeline_index") ?? ReadInt(item, "timelineIndex")));
        }

        return list.Count == 0 ? null : list;
    }

    private static (IReadOnlyList<ToolCallDelta>? ToolCalls, IReadOnlyList<ThinkingSegmentDelta>? ThinkingSegments)
        InferMissingTimelineIndexes(IReadOnlyList<ToolCallDelta>? toolCalls, IReadOnlyList<ThinkingSegmentDelta>? thinkingSegments)
    {
        if ((toolCalls is null || toolCalls.Count == 0) && (thinkingSegments is null || thinkingSegments.Count == 0))
            return (toolCalls, thinkingSegments);

        var hasPersistedTimeline =
            toolCalls?.Any(t => t.TimelineIndex is not null) == true
            || thinkingSegments?.Any(t => t.TimelineIndex is not null) == true;

        // Phase 1 — legacy data with no timeline at all: derive a display order
        // from content offsets so tools/thinking interleave as they streamed.
        if (!hasPersistedTimeline)
            (toolCalls, thinkingSegments) = InferTimelineFromOffsets(toolCalls, thinkingSegments);

        // Phase 2 — backfill any tool that is missing its content offset. On
        // restore the VM already holds the full message text, so a null offset
        // would make ApplyToolDelta pin the card to Content.Length (the very
        // end). Inheriting the preceding element's offset (timeline order)
        // keeps the card at its original spot — including inside the thinking
        // area, preserving the streamed layout.
        if (toolCalls?.Any(t => t.ContentOffset is null) == true)
            toolCalls = BackfillMissingToolOffsets(toolCalls, thinkingSegments);

        return (toolCalls, thinkingSegments);
    }

    private static (IReadOnlyList<ToolCallDelta>? ToolCalls, IReadOnlyList<ThinkingSegmentDelta>? ThinkingSegments)
        InferTimelineFromOffsets(IReadOnlyList<ToolCallDelta>? toolCalls, IReadOnlyList<ThinkingSegmentDelta>? thinkingSegments)
    {
        var toolIndexes = new Dictionary<int, int>();
        var thinkingIndexes = new Dictionary<int, int>();
        var toolGroups = (toolCalls ?? [])
            .Select((item, index) => new IndexedTool(item, index))
            .GroupBy(t => t.Item.ContentOffset ?? 0)
            .ToDictionary(g => g.Key, g => g.ToList());
        var thinkingGroups = (thinkingSegments ?? [])
            .Select((item, index) => new IndexedThinking(item, index))
            .GroupBy(t => t.Item.ContentOffset)
            .ToDictionary(g => g.Key, g => g.ToList());

        var sequence = 0;
        foreach (var offset in toolGroups.Keys.Concat(thinkingGroups.Keys).Distinct().OrderBy(x => x))
        {
            toolGroups.TryGetValue(offset, out var toolsAtOffset);
            thinkingGroups.TryGetValue(offset, out var thinkingAtOffset);
            var count = Math.Max(toolsAtOffset?.Count ?? 0, thinkingAtOffset?.Count ?? 0);
            for (var i = 0; i < count; i++)
            {
                if (thinkingAtOffset is not null && i < thinkingAtOffset.Count)
                    thinkingIndexes[thinkingAtOffset[i].Index] = sequence++;
                if (toolsAtOffset is not null && i < toolsAtOffset.Count)
                    toolIndexes[toolsAtOffset[i].Index] = sequence++;
            }
        }

        var restoredTools = toolCalls?.Select((t, i) => t with { TimelineIndex = toolIndexes[i] }).ToList();
        var restoredThinking = thinkingSegments?.Select((t, i) => t with { TimelineIndex = thinkingIndexes[i] }).ToList();
        return (restoredTools, restoredThinking);
    }

    private static IReadOnlyList<ToolCallDelta> BackfillMissingToolOffsets(
        IReadOnlyList<ToolCallDelta> toolCalls,
        IReadOnlyList<ThinkingSegmentDelta>? thinkingSegments)
    {
        // Walk all elements in timeline order, carrying the last known content
        // offset forward. Thinking offsets are always concrete; only tools can
        // be null. A null-offset tool before any known offset lands at 0.
        var events = new List<(int? Timeline, int Order, int ToolIndex, int? Offset)>();
        for (var i = 0; i < toolCalls.Count; i++)
            events.Add((toolCalls[i].TimelineIndex, i, i, toolCalls[i].ContentOffset));
        if (thinkingSegments is not null)
            for (var i = 0; i < thinkingSegments.Count; i++)
                events.Add((thinkingSegments[i].TimelineIndex, toolCalls.Count + i, -1, thinkingSegments[i].ContentOffset));

        var resolved = new int[toolCalls.Count];
        for (var i = 0; i < toolCalls.Count; i++)
            resolved[i] = toolCalls[i].ContentOffset ?? 0;

        var lastOffset = 0;
        foreach (var e in events.OrderBy(e => e.Timeline ?? int.MaxValue).ThenBy(e => e.Order))
        {
            if (e.Offset is { } known)
                lastOffset = known;
            else if (e.ToolIndex >= 0)
                resolved[e.ToolIndex] = lastOffset;
        }

        return toolCalls
            .Select((t, i) => t.ContentOffset is null ? t with { ContentOffset = resolved[i] } : t)
            .ToList();
    }

    private sealed record IndexedTool(ToolCallDelta Item, int Index);
    private sealed record IndexedThinking(ThinkingSegmentDelta Item, int Index);

    private static int? ReadInt(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed)) return parsed;
        return null;
    }

    private static double? ReadDouble(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), out var parsed)) return parsed;
        return null;
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static string MergeThinking(string first, string? second)
    {
        if (string.IsNullOrWhiteSpace(second)) return first;
        if (first.Contains(second, StringComparison.Ordinal)) return first;
        if (second.Contains(first, StringComparison.Ordinal)) return second;
        return first.TrimEnd() + "\n\n" + second.TrimStart();
    }

    private static bool IsRoutesModel(ProviderModel? model)
    {
        if (model is null) return false;
        return string.Equals(model.Id, "autoLLM", StringComparison.OrdinalIgnoreCase)
            || model.DisplayName.Contains("MolaGPT Routes", StringComparison.OrdinalIgnoreCase);
    }

    partial void OnActiveProviderChanged(IChatProvider? value)
    {
        OnPropertyChanged(nameof(IsExternalAgent));
        OnPropertyChanged(nameof(CanBranch));
        OnPropertyChanged(nameof(CanEditHistory));
        OnPropertyChanged(nameof(IsRoleChat));
        RefreshInteractionMode();
        OnPropertyChanged(nameof(ActiveProviderLabel));
        OnPropertyChanged(nameof(ActiveModelLabel));
    }

    partial void OnActiveModelChanged(ProviderModel? value)
    {
        OnPropertyChanged(nameof(ActiveModelLabel));
    }

    partial void OnAutoCollapseThinkingChanged(bool value)
    {
        foreach (var message in Messages)
            message.AutoCollapseThinkingOnComplete = value;
    }

}

public sealed class ConversationTouchedEventArgs : EventArgs
{
    public ConversationTouchedEventArgs(string id, string title, DateTimeOffset updatedAt, string? providerId)
        : this(id, title, updatedAt, providerId, null) { }

    public ConversationTouchedEventArgs(string id, string title, DateTimeOffset updatedAt, string? providerId, string? personaLabel)
    {
        Id = id;
        Title = title;
        UpdatedAt = updatedAt;
        ProviderId = providerId;
        PersonaLabel = personaLabel;
    }
    public string Id { get; }
    public string Title { get; }
    public DateTimeOffset UpdatedAt { get; }
    public string? ProviderId { get; }
    /// <summary>Persona display name bound to this conversation, or null when
    /// no persona is attached. Surfaced in the sidebar as the badge label.</summary>
    public string? PersonaLabel { get; }
}
