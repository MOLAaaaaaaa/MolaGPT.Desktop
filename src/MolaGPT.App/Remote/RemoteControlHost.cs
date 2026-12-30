using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Models;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Agents.Pi;
using MolaGPT.Core.Chat.Attachments;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Remote;
using MolaGPT.Core.Runtime;
using MolaGPT.Desktop.Services;
using MolaGPT.Desktop.Services.Remote;
using MolaGPT.Storage;
using MolaGPT.Storage.Repositories;
using MolaGPT.ViewModels;
using MolaGPT.ViewModels.Services;

namespace MolaGPT.App.Remote;

public enum RemoteControlState
{
    Off,
    Connecting,
    Online,
    Offline
}

/// <summary>
/// Remote control of this desktop's conversations from paired phones.
///
/// The desktop is the only place conversations live. Phones reach it through the
/// account's realtime relay, which forwards frames between the two and stores
/// nothing; the HTTP side only carries the conversation list and a heartbeat, so
/// the phone can show the computer while it is asleep. Protocol: the phone repo's
/// <c>docs/desktop-remote-design.md</c>.
///
/// Two links run side by side: the account relay while signed in, and the
/// account-less device namespace (RemoteControlHost.Anonymous.cs). Peers of the
/// anonymous link carry an <see cref="AnonPeerPrefix"/> inside this class, so the
/// per-peer state below never mixes the two.
/// </summary>
public sealed partial class RemoteControlHost : IRemoteApprovalChannel, IAsyncDisposable
{
    private const int Protocol = 1;
    private const int ListLimit = 50;
    // agent_desktops.php expires presence after 75 seconds, independently of the WebSocket.
    private TimeSpan PingInterval
    {
        get
        {
            lock (_gate)
                return _accountLink.State == RemoteControlState.Online && _remoteTurns.Count == 0
                    && !_busy.ContainsValue(true) && _peerQueues.Count == 0
                    ? TimeSpan.FromSeconds(50) : TimeSpan.FromSeconds(30);
        }
    }
    private static readonly TimeSpan ListDebounce = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(5);
    private const int PairingAttempts = 5;
    private const int MaxFrameBytes = 2 * 1024 * 1024;
    private const long MaxUploadBytes = 32L * 1024 * 1024;
    private const int UploadChunkBytes = 256 * 1024;
    private const int MaxUploadsPerPhone = 12;
    private const int MaxAttachmentsPerMessage = 20;
    private static readonly TimeSpan UploadIdle = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StagedLifetime = TimeSpan.FromMinutes(30);

    private readonly HttpClient _http;
    private readonly IWebProxy? _proxy;
    private readonly MolaGptAuthService _auth;
    private readonly ChatViewModel _chat;
    private readonly ComposerViewModel _composer;
    private readonly MessageRepository _messages;
    private readonly ConversationRepository _conversations;
    private readonly ProviderRegistry _providers;
    private readonly PairedPhoneStore _phones;
    private readonly RemoteApprovalRelay _approvalRelay;
    private readonly Func<Func<Task>, Task> _onUi;
    private readonly Action<string>? _log;
    private readonly string _base;
    private readonly string _machineId;
    private readonly string _machineName;
    private readonly string _appVersion;
    private readonly RemoteCommandJournal _journal;
    private readonly AnonApiClient? _anonApi;
    private readonly IToolGrantStore? _grantStore;
    private readonly BackgroundStreamService? _backgroundStreams;
    private readonly IActivityTracker _activity;
    private readonly UserQuestionService? _userQuestions;
    private static readonly TimeSpan RemoteInteractiveCooldown = TimeSpan.FromSeconds(15);
    private readonly Action<string, string> _onMessageWritten;
    private readonly System.ComponentModel.PropertyChangedEventHandler _onComposerPropertyChanged;
    private readonly System.ComponentModel.PropertyChangedEventHandler _onChatPropertyChanged;
    private readonly EventHandler<string>? _onStreamRegisteredOrEnded;
    private readonly EventHandler<BackgroundStreamCompletedEventArgs>? _onStreamCompleted;
    private readonly EventHandler<BackgroundStreamFailedEventArgs>? _onStreamFailed;
    private readonly Action<MolaGPT.Core.Chat.Tasks.AgentTask>? _onAgentTaskChanged;
    private volatile bool _composerSending;
    private readonly Channel<bool> _stateChanges = Channel.CreateBounded<bool>(1);
    private bool _disposed;

    private readonly object _gate = new();
    // peer -> conversation -> subscription
    private readonly Dictionary<string, Dictionary<string, Subscription>> _subscriptions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _peerQueues = new(StringComparer.Ordinal);

    /// <summary>The account pairing each account-link peer last authenticated as,
    /// so an unpair can find the connections it has to cut.</summary>
    private readonly Dictionary<string, string> _peerPairs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingApproval> _approvals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _remoteTurns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _seenRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _busy = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Upload> _uploads = new(StringComparer.Ordinal);
    private readonly string _uploadDirectory;
    private HashSet<string> _listed = new(StringComparer.Ordinal);

    private readonly Channel<(string ConversationId, string MessageId)> _writes =
        Channel.CreateUnbounded<(string, string)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _listSignal = new(0);
    private long _listDueAtMs;

    private const string AnonPeerPrefix = "anon:";

    /// <summary>One relay connection: the account one or the anonymous one.</summary>
    private sealed class Link(bool anonymous)
    {
        public bool Anonymous { get; } = anonymous;
        public CancellationTokenSource? Cts;
        public Task? Run;
        public RemoteControlState State = RemoteControlState.Off;
        public Channel<(string Peer, byte[] Frame)>? Outbox;
        public CancellationTokenSource? ConnectionAbort;
        public long QueuedBytes;
        public string? LastPublished;
    }

    private readonly Link _accountLink = new(false);
    private readonly Link _anonLink = new(true);

    // Bounded-send accounting (anonymous link): a phone that stops reading must
    // be shed, and a wedged device socket must reconnect, not buffer forever.
    private readonly Dictionary<string, long> _outboxPerPeer = new(StringComparer.Ordinal);
    private readonly HashSet<string> _outboxDroppedPeers = new(StringComparer.Ordinal);

    // The list, write pump and state tick serve both links; they run while either does.
    private CancellationTokenSource? _coreCts;
    private Task? _coreRun;

    public RemoteControlHost(
        HttpClient http,
        MolaGptAuthService auth,
        ChatViewModel chat,
        ComposerViewModel composer,
        MessageRepository messages,
        ConversationRepository conversations,
        ProviderRegistry providers,
        PairedPhoneStore phones,
        RemoteApprovalRelay approvalRelay,
        Func<Func<Task>, Task> onUi,
        string machineId,
        string machineName,
        string dataRoot,
        Action<string>? log = null,
        string? baseUrl = null,
        IWebProxy? proxy = null,
        AnonApiClient? anonApi = null,
        IToolGrantStore? grantStore = null,
        BackgroundStreamService? backgroundStreams = null,
        IActivityTracker? activity = null,
        UserQuestionService? userQuestions = null,
        AgentApprovalService? agentApprovals = null)
    {
        _http = http;
        _proxy = proxy;
        _auth = auth;
        _chat = chat;
        _composer = composer;
        _messages = messages;
        _conversations = conversations;
        _providers = providers;
        _phones = phones;
        _approvalRelay = approvalRelay;
        _onUi = onUi;
        _machineId = machineId;
        _machineName = string.IsNullOrWhiteSpace(machineName) ? Environment.MachineName : machineName.Trim();
        _log = log;
        _base = baseUrl ?? "https://chatgpt.wljay.cn/v2";
        _anonApi = anonApi;
        _grantStore = grantStore;
        _backgroundStreams = backgroundStreams;
        _activity = activity ?? NullActivityTracker.Instance;
        _userQuestions = userQuestions;
        _agentApprovals = agentApprovals;
        _composerSending = composer.IsSending;
        _appVersion = typeof(RemoteControlHost).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "0";
        var journalDirectory = Path.Combine(dataRoot, "remote-command-journal");
        PruneJournal(journalDirectory);
        _journal = new RemoteCommandJournal(journalDirectory);
        _uploadDirectory = Path.Combine(dataRoot, "remote-uploads");
        ClearUploadDirectory();

        _onMessageWritten = (conversationId, messageId) =>
        {
            if (HasSubscribers(conversationId)) _writes.Writer.TryWrite((conversationId, messageId));
        };
        _messages.MessageWritten += _onMessageWritten;
        _messages.ConversationRewritten += OnConversationRewritten;
        _conversations.TimelineChanged += OnConversationRewritten;
        _conversations.ConversationChanged += OnConversationChanged;
        // Switches flipped on the desktop reach a phone watching the same conversation.
        _onComposerPropertyChanged = (_, e) =>
        {
            if (e.PropertyName == nameof(ComposerViewModel.IsSending))
            {
                _composerSending = _composer.IsSending;
                MarkStateSyncNeeded();
            }
            if (e.PropertyName is nameof(ComposerViewModel.EnableNetwork) or nameof(ComposerViewModel.EnableThinking)
                or nameof(ComposerViewModel.ReasoningEffort))
                PushSettingsOnScreen();
            if (e.PropertyName == nameof(ComposerViewModel.QueueDuringTaskByDefault))
                foreach (var id in WatchedConversations()) PushPendingInputs(id);
            // The approval mode is one for the whole app, so every watched conversation hears it.
            if (e.PropertyName == nameof(ComposerViewModel.ApprovalMode)) PushSettingsToAll();
        };
        _composer.PropertyChanged += _onComposerPropertyChanged;
        _onChatPropertyChanged = (_, e) =>
        {
            if (e.PropertyName == nameof(ChatViewModel.ActiveModel)) PushSettingsOnScreen();
        };
        _chat.PropertyChanged += _onChatPropertyChanged;
        if (_backgroundStreams is not null)
        {
            _onStreamRegisteredOrEnded = (_, _) => MarkStateSyncNeeded();
            _onStreamCompleted = (_, _) => MarkStateSyncNeeded();
            _onStreamFailed = (_, _) => MarkStateSyncNeeded();
            _backgroundStreams.TaskRegistered += _onStreamRegisteredOrEnded;
            _backgroundStreams.TaskEnded += _onStreamRegisteredOrEnded;
            _backgroundStreams.TaskCompleted += _onStreamCompleted;
            _backgroundStreams.TaskFailed += _onStreamFailed;
        }
        if (_chat.Tasks is { } tasks)
        {
            _onAgentTaskChanged = _ => MarkStateSyncNeeded();
            tasks.Changed += _onAgentTaskChanged;
        }
        if (_userQuestions is not null) _userQuestions.Changed += OnUserQuestionChanged;
        _chat.AgentSettingsChanged += PushAgentSettings;
        _providers.Changed += OnProvidersChanged;
        _composer.PendingInputsChanged += PushPendingInputs;
        _composer.DispatchChanged += OnDispatchChanged;
        if (_agentApprovals is not null) _agentApprovals.Changed += OnAgentApprovalsChanged;
    }

    // One queued signal covers all changes until the next snapshot.
    private void MarkStateSyncNeeded() => _stateChanges.Writer.TryWrite(true);

    /// <summary>The better of the two links: online if either is.</summary>
    public RemoteControlState State
    {
        get { lock (_gate) return CombinedState(); }
    }

    private RemoteControlState CombinedState()
    {
        var states = new[] { _accountLink.State, _anonLink.State };
        return states.Contains(RemoteControlState.Online) ? RemoteControlState.Online
            : states.Contains(RemoteControlState.Connecting) ? RemoteControlState.Connecting
            : states.Contains(RemoteControlState.Offline) ? RemoteControlState.Offline
            : RemoteControlState.Off;
    }

    public event Action? StateChanged;

    /// <summary>
    /// A phone finished pairing: its name, and whether it paired through the account
    /// rather than a code typed at this desk.
    /// </summary>
    public event Action<string, bool>? Paired;

    public PairedPhoneStore Phones => _phones;

    /// <summary>Whether a phone has talked to this desktop over the current connection.</summary>
    public bool HasConnectedPhones
    {
        get { lock (_gate) return _peerQueues.Count > 0; }
    }

    public event Action? ConnectedPhonesChanged;

    public bool AccountRunning { get { lock (_gate) return _accountLink.Run is not null; } }
    public bool AnonymousRunning { get { lock (_gate) return _anonLink.Run is not null; } }

    // ---- lifecycle ------------------------------------------------------------

    /// <summary>Starts the account link.</summary>
    public void Start() => StartLink(_accountLink);

    private void StartLink(Link link)
    {
        lock (_gate)
        {
            if (_disposed || link.Run is not null) return;
            link.Cts = new CancellationTokenSource();
            var token = link.Cts.Token;
            link.Run = Task.Run(() => SocketLoopAsync(link, token));
            if (_coreRun is null)
            {
                _coreCts = new CancellationTokenSource();
                var core = _coreCts.Token;
                _coreRun = Task.Run(() => RunCoreAsync(core));
            }
            _approvalRelay.Attach(this);
        }
        SetLinkState(link, RemoteControlState.Connecting);
        if (!link.Anonymous) ScheduleList(TimeSpan.Zero);
    }

    public async Task StopAccountAsync()
    {
        if (!await StopLinkAsync(_accountLink).ConfigureAwait(false)) return;
        using var offline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await PostDirectoryAsync(new JsonObject { ["kind"] = "offline", ["machineId"] = _machineId }, offline.Token).ConfigureAwait(false); }
        catch (Exception ex) { Log($"offline: {ex.Message}"); }
    }

    public async Task StopAnonymousAsync()
    {
        if (!await StopLinkAsync(_anonLink).ConfigureAwait(false)) return;
        lock (_gate) _anonymousSessions.Clear();
        await OnAnonymousStoppedAsync().ConfigureAwait(false);
    }

    /// <summary>Stops one link; the shared loops stop with the last one. False if it was not running.</summary>
    private async Task<bool> StopLinkAsync(Link link)
    {
        CancellationTokenSource? cts;
        Task? run;
        CancellationTokenSource? coreCts = null;
        Task? coreRun = null;
        lock (_gate)
        {
            cts = link.Cts;
            run = link.Run;
            link.Cts = null;
            link.Run = null;
            if (cts is not null && _accountLink.Run is null && _anonLink.Run is null)
            {
                coreCts = _coreCts;
                coreRun = _coreRun;
                _coreCts = null;
                _coreRun = null;
            }
        }
        if (cts is null) return false;
        cts.Cancel();
        coreCts?.Cancel();
        // The loops may be waiting on the UI thread, which may be the one stopping us.
        var loops = new[] { run, coreRun }.OfType<Task>().ToArray();
        await Task.WhenAny(Task.WhenAll(loops), Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        cts.Dispose();
        coreCts?.Dispose();
        DropUploads(upload => IsOn(link, upload.Peer));
        if (coreCts is not null)
        {
            _approvalRelay.Attach(null);
            foreach (var pending in TakeAllApprovals()) pending.Tcs.TrySetResult(RemoteApprovalDecisions.Deny);
        }
        SetLinkState(link, RemoteControlState.Off);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _messages.MessageWritten -= _onMessageWritten;
        _messages.ConversationRewritten -= OnConversationRewritten;
        _conversations.TimelineChanged -= OnConversationRewritten;
        _conversations.ConversationChanged -= OnConversationChanged;
        _composer.PropertyChanged -= _onComposerPropertyChanged;
        _chat.PropertyChanged -= _onChatPropertyChanged;
        if (_backgroundStreams is not null)
        {
            if (_onStreamRegisteredOrEnded is not null)
            {
                _backgroundStreams.TaskRegistered -= _onStreamRegisteredOrEnded;
                _backgroundStreams.TaskEnded -= _onStreamRegisteredOrEnded;
            }
            if (_onStreamCompleted is not null) _backgroundStreams.TaskCompleted -= _onStreamCompleted;
            if (_onStreamFailed is not null) _backgroundStreams.TaskFailed -= _onStreamFailed;
        }
        if (_chat.Tasks is { } tasks && _onAgentTaskChanged is not null)
            tasks.Changed -= _onAgentTaskChanged;
        if (_userQuestions is not null) _userQuestions.Changed -= OnUserQuestionChanged;
        _chat.AgentSettingsChanged -= PushAgentSettings;
        _providers.Changed -= OnProvidersChanged;
        _composer.PendingInputsChanged -= PushPendingInputs;
        _composer.DispatchChanged -= OnDispatchChanged;
        if (_agentApprovals is not null) _agentApprovals.Changed -= OnAgentApprovalsChanged;
        await StopAccountAsync().ConfigureAwait(false);
        await StopAnonymousAsync().ConfigureAwait(false);
    }

    private async Task RunCoreAsync(CancellationToken ct)
    {
        ScheduleList(TimeSpan.Zero);
        await Task.WhenAll(
            DirectoryLoopAsync(ct),
            WritePumpAsync(ct),
            StateTickAsync(ct)).ConfigureAwait(false);
    }

    private void SetLinkState(Link link, RemoteControlState state)
    {
        lock (_gate)
        {
            if (_disposed && state != RemoteControlState.Off) return;
            if (link.State == state) return;
            var before = CombinedState();
            link.State = state;
            if (CombinedState() == before) return;
        }
        StateChanged?.Invoke();
    }

    private Link LinkOf(string peer) => peer.StartsWith(AnonPeerPrefix, StringComparison.Ordinal) ? _anonLink : _accountLink;

    private bool IsOn(Link link, string peer) => ReferenceEquals(LinkOf(peer), link);

    private static string RawPeer(string peer) =>
        peer.StartsWith(AnonPeerPrefix, StringComparison.Ordinal) ? peer[AnonPeerPrefix.Length..] : peer;

    // ---- account pairing ------------------------------------------------------

    /// <summary>
    /// Removes an account pairing and everything it still holds open: the phone's
    /// conversation subscriptions, its uploads, and session tool grants (which may
    /// have been answered from that phone). A request already running finishes,
    /// but rechecks the pairing before it leaves anything behind.
    /// </summary>
    public void Unpair(string pairId)
    {
        _phones.Remove(pairId);
        lock (_gate)
        {
            foreach (var peer in _peerPairs.Where(p => p.Value == pairId).Select(p => p.Key).ToList())
            {
                _peerPairs.Remove(peer);
                _subscriptions.Remove(peer);
                _agentWatches.Remove(peer);
            }
        }
        DropUploads(upload => upload.PairId == pairId);
        _grantStore?.ClearSessionGrants();
    }

    /// <summary>Whether the pairing a request runs under still stands. For an
    /// anonymous phone that also means its session is still the live one.</summary>
    private bool PairingActive(string peer, string pairId, bool anonymous)
    {
        if (anonymous)
        {
            lock (_gate)
                if (!_anonymousSessions.TryGetValue(peer, out var session) || !session.Ready || session.PairId != pairId)
                    return false;
        }
        return _phones.IsActive(pairId);
    }

    /// <summary>Automatically pairs devices authenticated to the same account by
    /// the relay. Codes typed at this desk go through the anonymous link instead.</summary>
    private JsonObject HandleAccountPair(JsonObject args)
    {
        var phoneKey = Text(args, "pub") ?? throw new RemoteError("bad_request", "缺少配对数据");
        var device = Text(args, "device") is { Length: > 0 } name ? name[..Math.Min(name.Length, 60)] : "远程设备";
        var deviceId = Text(args, "deviceId");

        string desktopKey;
        byte[] secret;
        try { (desktopKey, secret) = RemotePairing.Agree(RemotePairing.AccountPairingContext, phoneKey); }
        catch (Exception) { throw new RemoteError("bad_request", "配对数据无效，请重试"); }
        var pairId = RemotePairing.NewPairId();
        _phones.Add(pairId, device, deviceId, secret);
        Log($"paired {device}");
        Paired?.Invoke(device, true);
        return new JsonObject
        {
            ["pairId"] = pairId,
            ["pub"] = desktopKey,
            ["mac"] = Convert.ToBase64String(
                HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes($"{RemotePairing.AccountPairingContext}|{phoneKey}|{desktopKey}|{pairId}"))),
            ["machineName"] = _machineName
        };
    }

    // ---- realtime socket ------------------------------------------------------

    private async Task SocketLoopAsync(Link link, CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            var renewed = false;
            try
            {
                var ticket = await GetTicketAsync(link, ct).ConfigureAwait(false);
                if (ticket is null)
                {
                    // Anonymous idle: retry after the wait handled in GetTicketAsync.
                    attempt = 0;
                    continue;
                }
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (_gate) link.ConnectionAbort = connection;
                if (link.Anonymous) UpdateAnonymousIdleDeadline();
                using var socket = new ClientWebSocket();
                if (_proxy is not null) socket.Options.Proxy = _proxy;
                socket.Options.SetRequestHeader("User-Agent", UserAgentProvider.FixedUa);
                socket.Options.SetRequestHeader("Authorization", "Bearer " + ticket);
                // The relay pings every 20 seconds. Client pings are only a backstop.
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(45);
                socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
                var uri = new UriBuilder(_base + "/agent-realtime") { Scheme = new Uri(_base).Scheme == "https" ? "wss" : "ws" };
                await socket.ConnectAsync(uri.Uri, connection.Token).ConfigureAwait(false);
                attempt = 0;
                var outbox = Channel.CreateUnbounded<(string Peer, byte[] Frame)>(new UnboundedChannelOptions { SingleReader = true });
                lock (_gate)
                {
                    link.Outbox = outbox;
                    link.QueuedBytes = 0;
                    foreach (var peer in _outboxPerPeer.Keys.Where(peer => IsOn(link, peer)).ToList()) _outboxPerPeer.Remove(peer);
                    _outboxDroppedPeers.RemoveWhere(peer => IsOn(link, peer));
                }
                SetLinkState(link, RemoteControlState.Online);
                MarkStateSyncNeeded();
                ScheduleList(TimeSpan.Zero);
                Log(link.Anonymous ? "anon connected" : "connected");
                var writer = WriteLoopAsync(link, socket, outbox.Reader, connection.Token);
                try { renewed = await ReadLoopAsync(link, socket, connection.Token).ConfigureAwait(false); }
                finally
                {
                    connection.Cancel();
                    try { await writer.ConfigureAwait(false); } catch (OperationCanceledException) { }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (OperationCanceledException) when (link.Anonymous && AnonymousRoomCode is null && !_phones.AnonymousAny())
            {
                renewed = true; // The next ticket waits for pairing.
            }
            catch (Exception ex)
            {
                Log($"socket: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                bool lastPeerGone;
                lock (_gate)
                {
                    link.ConnectionAbort = null;
                    link.Outbox?.Writer.TryComplete();
                    link.Outbox = null;
                    // Peers are per connection; phones open their conversations again.
                    foreach (var peer in _subscriptions.Keys.Where(peer => IsOn(link, peer)).ToList()) _subscriptions.Remove(peer);
                    foreach (var peer in _peerPairs.Keys.Where(peer => IsOn(link, peer)).ToList()) _peerPairs.Remove(peer);
                    var gone = _peerQueues.Keys.Where(peer => IsOn(link, peer)).ToList();
                    foreach (var peer in gone) _peerQueues.Remove(peer);
                    lastPeerGone = gone.Count > 0 && _peerQueues.Count == 0;
                }
                if (lastPeerGone) ConnectedPhonesChanged?.Invoke();
                // Uploads in flight belonged to peers of this connection; finished ones wait for a send.
                DropUploads(upload => upload.Staged is null && IsOn(link, upload.Peer));
                if (!ct.IsCancellationRequested) SetLinkState(link, RemoteControlState.Offline);
            }

            // The relay recycles every socket after half an hour; that is not a failure.
            var delay = renewed ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(30, 2 << Math.Min(attempt++, 4)));
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<string?> GetTicketAsync(Link link, CancellationToken ct)
    {
        if (link.Anonymous)
        {
            while (!_phones.AnonymousAny() && AnonymousRoomCode is null)
            {
                SetLinkState(link, RemoteControlState.Off);
                await _anonTicketWake.WaitAsync(ct).ConfigureAwait(false);
            }
            try { return await _anonApi!.FetchTicketAsync(ct).ConfigureAwait(false); }
            catch (AnonApiException ex) when (ex.Code is "idle" or "closed")
            {
                // Nothing to relay for right now: no grant and no open pairing
                // window. Wait quietly instead of hot-looping the ticket endpoint.
                SetLinkState(link, RemoteControlState.Off);
                var wake = _anonTicketWake;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try { await wake.WaitAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                return null;
            }
        }
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"{_base}/api/auth/agent_realtime.php?role=device&machineId={Uri.EscapeDataString(_machineId)}");
        AttachAuth(request);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return doc.RootElement.GetProperty("ticket").GetString() ?? throw new InvalidDataException("No ticket.");
    }

    private async Task WriteLoopAsync(Link link, ClientWebSocket socket, ChannelReader<(string Peer, byte[] Frame)> outbox, CancellationToken ct)
    {
        await foreach (var (peer, frame) in outbox.ReadAllAsync(ct).ConfigureAwait(false))
        {
            // Frames of a shed peer are drained, not sent, so their bytes stop
            // counting the moment the writer passes them.
            if (!IsPeerShed(peer))
                await socket.SendAsync(frame, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            OutboxReleased(link, peer, frame.Length);
        }
    }

    /// <summary>Reads until the socket closes. True when the relay asked for a renewal.</summary>
    private async Task<bool> ReadLoopAsync(Link link, ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var message = new ArrayBufferWriter<byte>();
        while (socket.State == WebSocketState.Open)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return socket.CloseStatusDescription == "renew";
            message.Write(buffer.AsSpan(0, result.Count));
            if (message.WrittenCount > MaxFrameBytes) throw new InvalidDataException("Frame too large.");
            if (!result.EndOfMessage) continue;
            try { OnFrame(link, message.WrittenSpan); }
            catch (Exception ex) { Log($"frame: {ex.Message}"); }
            message.Clear();
        }
        return false;
    }

    private void OnFrame(Link link, ReadOnlySpan<byte> raw)
    {
        if (JsonNode.Parse(raw) is not JsonObject frame) return;
        if (Text(frame, "from") is { } from && frame["body"] is JsonObject body)
        {
            if (link.Anonymous) AnonOnPeerFrame(AnonPeerPrefix + from, body);
            else _ = HandleRequestAsync(from, body);
            return;
        }
        if (Text(frame, "kind") == "gone" && Text(frame, "peer") is { } goneRaw)
        {
            var gone = link.Anonymous ? AnonPeerPrefix + goneRaw : goneRaw;
            AnonPeerGone(gone);
            bool lastPeer;
            lock (_gate)
            {
                _subscriptions.Remove(gone);
                _peerPairs.Remove(gone);
                lastPeer = _peerQueues.Remove(gone) && _peerQueues.Count == 0;
            }
            if (lastPeer) ConnectedPhonesChanged?.Invoke();
            DropUploads(upload => upload.Staged is null && upload.Peer == gone);
        }
    }

    private void SendToPeer(string peer, JsonObject body)
    {
        if (!LinkOf(peer).Anonymous) SendFrame(peer, body);
        else if (AnonSealForPeer(peer, body) is { } sealedFrame) SendFrame(peer, sealedFrame);
    }

    private void SendFrame(string peer, JsonObject body) =>
        EnqueueOutbox(peer, Encoding.UTF8.GetBytes(new JsonObject { ["to"] = RawPeer(peer), ["body"] = body }.ToJsonString()));

    private void EnqueueOutbox(string peer, byte[] bytes)
    {
        const long perPeerCap = 8L * 1024 * 1024;
        const long totalCap = 32L * 1024 * 1024;
        var link = LinkOf(peer);
        bool abortSocket = false;
        lock (_gate)
        {
            var outbox = link.Outbox;
            if (outbox is null) return;
            if (_outboxDroppedPeers.Contains(peer)) return;
            link.QueuedBytes += bytes.Length;
            _outboxPerPeer[peer] = _outboxPerPeer.GetValueOrDefault(peer) + bytes.Length;
            outbox.Writer.TryWrite((peer, bytes));
            if (!link.Anonymous) return;
            if (_outboxPerPeer[peer] > perPeerCap)
            {
                _outboxDroppedPeers.Add(peer);
                _subscriptions.Remove(peer);
                // Ask the relay to close that phone; its queued frames drain unsent.
                WriteRelayDrop(link, peer);
                Log("shed peer (send queue)");
            }
            else if (link.QueuedBytes > totalCap)
            {
                abortSocket = true;
            }
        }
        if (abortSocket)
        {
            Log("send queue full; reconnecting device socket");
            try { link.ConnectionAbort?.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Asks the relay to close a phone. Caller holds <see cref="_gate"/>.</summary>
    private static void WriteRelayDrop(Link link, string peer)
    {
        if (link.Outbox is not { } outbox) return;
        var frame = Encoding.UTF8.GetBytes(new JsonObject { ["kind"] = "drop", ["peer"] = RawPeer(peer) }.ToJsonString());
        link.QueuedBytes += frame.Length;
        outbox.Writer.TryWrite(("relay-drop:" + peer, frame));
    }

    private bool IsPeerShed(string peer)
    {
        lock (_gate) return _outboxDroppedPeers.Contains(peer);
    }

    private void OutboxReleased(Link link, string peer, long length)
    {
        lock (_gate)
        {
            link.QueuedBytes -= length;
            if (!_outboxPerPeer.TryGetValue(peer, out var queued)) return;
            queued -= length;
            if (queued <= 0) _outboxPerPeer.Remove(peer);
            else _outboxPerPeer[peer] = queued;
        }
    }

    // ---- requests -------------------------------------------------------------

    private sealed class RemoteError(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private int _accessRevision;

    internal void SetAgentAccess(IEnumerable<string> allowed)
    {
        lock (_gate)
        {
            _composer.SetRemoteAgentAccess(allowed);
            Interlocked.Increment(ref _accessRevision);
            _agentProjects.Clear();
            // Invalidate parent snapshots as well: they may contain child approvals and tasks.
            foreach (var (peer, mine) in _subscriptions.ToArray())
                foreach (var id in mine.Keys)
                    PushTo(peer, id, "reset", new JsonObject());
            _subscriptions.Clear();
            _agentWatches.Clear();
        }
        ScheduleList(TimeSpan.Zero);
    }

    private bool AllowedConversation(string id) =>
        _conversations.Get(id) is not { } row || _composer.RemoteConversationAllowed(row);

    private static RemoteError AccessDenied() =>
        new("agent_disabled", "第三方 Agent 远程访问未授权，请在电脑端「设置 → 远程控制」中开启。");

    private void CheckAccess(JsonObject args)
    {
        if (!_composer.RemoteProviderAllowed(Text(args, "providerId")) ||
            Text(args, "conversationId") is { } conversation && !AllowedConversation(conversation))
            throw AccessDenied();
    }

    private async Task HandleRequestAsync(string peer, JsonObject body, string? sessionPairId = null)
    {
        var id = Text(body, "id");
        var op = Text(body, "op");
        if (id is null || op is null) return;

        // One request at a time per phone, so an open and the close after it land in order.
        SemaphoreSlim queue;
        var firstPeer = false;
        lock (_gate)
        {
            if (!_peerQueues.TryGetValue(peer, out queue!))
            {
                firstPeer = _peerQueues.Count == 0;
                _peerQueues[peer] = queue = new SemaphoreSlim(1, 1);
            }
        }
        if (firstPeer) ConnectedPhonesChanged?.Invoke();
        await queue.WaitAsync().ConfigureAwait(false);
        string? opened = null;
        IDisposable? rpcLease = null;
        try
        {
            JsonNode? data;
            var args = ParseArgs(Text(body, "a"));
            // Pairing ops are for the account link; an anonymous session is
            // already paired and must not mint account pairings.
            if (sessionPairId is null && op == "pair_account")
            {
                // The relay only forwards terminal requests from this desktop's account.
                rpcLease = _activity.Acquire("remote-pair-account");
                data = HandleAccountPair(args);
            }
            else if (sessionPairId is null && op == "pair")
            {
                // Codes typed at this desk pair over the anonymous link now.
                throw new RemoteError("no_pairing", "请更新客户端后重新配对");
            }
            else
            {
                // An anonymous frame was authenticated before it queued; the phone
                // may have been unpaired while it waited.
                if (sessionPairId is not null && !PairingActive(peer, sessionPairId, anonymous: true))
                    throw new RemoteError("unpaired", "配对已失效，请重新配对");
                var pairId = sessionPairId ?? Authenticate(body, id, op);
                if (sessionPairId is null)
                    lock (_gate) _peerPairs[peer] = pairId;
                rpcLease = _activity.Acquire("remote-rpc");
                var revision = Volatile.Read(ref _accessRevision);
                CheckAccess(args);
                (data, opened) = op switch
                {
                    "hello" => (Hello(), null),
                    "open" => (await OpenAsync(peer, args).ConfigureAwait(false), Text(args, "conversationId")),
                    "close" => (Close(peer, args), null),
                    "older" => (await OlderAsync(args).ConfigureAwait(false), null),
                    "full" => (await FullAsync(args).ConfigureAwait(false), null),
                    "send" => (await SendAsync(pairId, args).ConfigureAwait(false), null),
                    "new_defaults" => (await NewDefaultsAsync(args).ConfigureAwait(false), null),
                    "create" => (await CreateAsync(pairId, args).ConfigureAwait(false), null),
                    "upload_begin" => (await UploadBeginAsync(peer, pairId, args).ConfigureAwait(false), null),
                    "upload_chunk" => (UploadChunk(pairId, args), null),
                    "upload_end" => (await UploadEndAsync(pairId, args).ConfigureAwait(false), null),
                    "upload_cancel" => (UploadCancel(pairId, args), null),
                    "stop" => (await StopTurnAsync(args).ConfigureAwait(false), null),
                    "dispatch" => (await DispatchActionAsync(peer, args).ConfigureAwait(false), null),
                    "stop_task" => (await StopTaskAsync(args).ConfigureAwait(false), null),
                    "agent_open" => (await AgentOpenAsync(peer, args).ConfigureAwait(false), null),
                    "agent_close" => (AgentClose(peer), null),
                    "approve" => (await RespondOnUiAsync(peer, args, true).ConfigureAwait(false), null),
                    "answer_question" => (await RespondOnUiAsync(peer, args, false).ConfigureAwait(false), null),
                    "models" => (await ModelsAsync(args).ConfigureAwait(false), null),
                    "agent_retry" => (await RunMessageAsync(pairId, RequiredConversation(args), args,
                        (id, _, _) => _composer.RetryAgentFromRemote(id, RequiredMessage(args))).ConfigureAwait(false), null),
                    "agent_branch" => (await BranchAgentAsync(args).ConfigureAwait(false), null),
                    "input_default" => (await SetInputDefaultAsync(peer, args).ConfigureAwait(false), null),
                    "input_withdraw" or "input_steer" => (await ChangeInputAsync(peer, args, op == "input_steer").ConfigureAwait(false), null),
                    "agent_plan" => (await AgentPlanAsync(args).ConfigureAwait(false), null),
                    "agent_sessions" => (await AgentSessionsAsync(args).ConfigureAwait(false), null),
                    "agent_continue" => (await AgentContinueAsync(args).ConfigureAwait(false), null),
                    "agent_projects" => (await AgentProjectsAsync(args).ConfigureAwait(false), null),
                    "file" => (await FileAsync(args).ConfigureAwait(false), null),
                    "configure" => (await ConfigureAsync(args).ConfigureAwait(false), null),
                    "approval_mode" => (await ApprovalModeAsync(args).ConfigureAwait(false), null),
                    _ => throw new RemoteError("unknown_op", "电脑端版本不支持此操作，请更新")
                };

                if (revision != Volatile.Read(ref _accessRevision)) throw AccessDenied();
                if (!PairingActive(peer, pairId, anonymous: sessionPairId is not null))
                {
                    // Unpaired while this ran: take back what it may have opened.
                    lock (_gate)
                    {
                        _subscriptions.Remove(peer);
                        _agentWatches.Remove(peer);
                    }
                    throw new RemoteError("unpaired", "配对已失效，请重新配对");
                }
            }
            SendToPeer(peer, new JsonObject { ["v"] = Protocol, ["re"] = id, ["ok"] = true, ["data"] = data });
            if (opened is not null) FinishOpening(peer, opened);
            if (op == "agent_open") FinishAgentOpen(peer);
            _activity.Pulse("remote-interactive", RemoteInteractiveCooldown);
        }
        catch (RemoteSendRefusedException error)
        {
            SendToPeer(peer, new JsonObject
            {
                ["v"] = Protocol, ["re"] = id, ["ok"] = false, ["code"] = error.Code, ["message"] = error.Message
            });
        }
        catch (RemoteError error)
        {
            Log($"{op} refused: {error.Code}");
            SendToPeer(peer, new JsonObject
            {
                ["v"] = Protocol, ["re"] = id, ["ok"] = false, ["code"] = error.Code, ["message"] = error.Message
            });
        }
        catch (Exception ex)
        {
            Log($"{op} failed: {ex.GetType().Name}: {ex.Message}");
            SendToPeer(peer, new JsonObject
            {
                ["v"] = Protocol, ["re"] = id, ["ok"] = false, ["code"] = "internal", ["message"] = "电脑端处理请求失败"
            });
        }
        finally
        {
            rpcLease?.Dispose();
            queue.Release();
        }
    }

    /// <summary>Checks the request is signed by a paired phone, and returns its pair.</summary>
    private string Authenticate(JsonObject body, string id, string op)
    {
        var pairId = Text(body, "pair") ?? string.Empty;
        var args = Text(body, "a") ?? string.Empty;
        var timestamp = body["ts"] is JsonValue value && value.TryGetValue<long>(out var ts) ? ts : 0;
        var secret = _phones.Secret(pairId)
                     ?? throw new RemoteError("unpaired", "配对已失效，请重新配对");
        if (!RemotePairing.SignatureMatches(secret, id, op, timestamp, pairId, args, Text(body, "sig")))
            throw new RemoteError("bad_signature", "身份验证失败，请重新配对");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (Math.Abs(now - timestamp) > ClockSkew.TotalMilliseconds)
            throw new RemoteError("stale", "设备时间不一致，请校准后重试");
        lock (_gate)
        {
            if (_seenRequests.Count > 2000)
                foreach (var old in _seenRequests.Where(p => now - p.Value > ReplayWindow.TotalMilliseconds).Select(p => p.Key).ToList())
                    _seenRequests.Remove(old);
            if (!_seenRequests.TryAdd(pairId + ":" + id, now))
                throw new RemoteError("replay", "请求重复");
        }
        _phones.Touch(pairId);
        return pairId;
    }

    private JsonObject Hello() => new()
    {
        ["machineName"] = _machineName,
        ["appVersion"] = _appVersion,
        ["protocol"] = Protocol,
        ["userQuestionsV1"] = true
    };

    // ---- conversation content -------------------------------------------------

    private sealed class Subscription
    {
        public long Seq;
        public bool UserQuestionsV1;
        /// <summary>Events produced while the snapshot was being read; sent after it.</summary>
        public List<(string Event, JsonNode Data)>? Pending = [];
    }

    private sealed record ConversationInfo(JsonObject Json, bool Busy);

    private async Task<JsonObject> OpenAsync(string peer, JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        var limit = Math.Clamp(Int(args, "limit") ?? 30, 1, 60);
        var questionsV1 = UserQuestionWire.DeclaresV1(args);
        long startSeq;

        // Subscribe before reading, so nothing written in between is missed.
        lock (_gate)
        {
            if (!AllowedConversation(conversationId)) throw AccessDenied();
            if (!_subscriptions.TryGetValue(peer, out var mine))
                _subscriptions[peer] = mine = new(StringComparer.Ordinal);
            // Keep the cursor monotonic when reopening on the same connection.
            // A phone can then discard events from before this snapshot.
            startSeq = mine.TryGetValue(conversationId, out var previous) ? previous.Seq : 0;
            mine[conversationId] = new Subscription { Seq = startSeq, UserQuestionsV1 = questionsV1 };
            if (_agentWatches.TryGetValue(peer, out var watch) && watch.ConversationId == conversationId)
                _agentWatches.Remove(peer);
        }
        MarkStateSyncNeeded();
        try
        {
            var info = await DescribeAsync(conversationId).ConfigureAwait(false);
            var rows = await Task.Run(() => _messages.List(conversationId)).ConfigureAwait(false);
            var (messages, hasOlder) = Page(rows, rows.Count, limit, new MessageProjector(this, conversationId, () => rows));
            TrackExternalAgents(conversationId, rows, live: info.Busy, reload: true);
            var family = info.Json["settings"]?["family"]?.GetValue<string>();
            if (family == "agent") _ = DiscoverExternalAgentsAsync(conversationId);
            var summaries = family is "work" or "byok" ? ChatViewModel.ReadStoredSubagents(rows) : null;
            lock (_gate)
            {
                if (summaries is { Count: > 0 }) _workHistory[conversationId] = summaries;
                else _workHistory.Remove(conversationId);
            }
            lock (_gate) _busy[conversationId] = info.Busy;
            var pendingQuestion = questionsV1 ? _userQuestions?.GetPending(conversationId) : null;
            var serverNowMs = _userQuestions?.UtcNowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var snapshot = UserQuestionWire.OpenQuestionData(pendingQuestion, serverNowMs);
            snapshot["seq"] = startSeq;
            snapshot["conversation"] = info.Json;
            snapshot["messages"] = messages;
            snapshot["hasOlder"] = hasOlder;
            snapshot["approvals"] = new JsonArray(ApprovalsFor(conversationId).Select(p => (JsonNode)ApprovalFor(p, conversationId)).ToArray());
            snapshot["tasks"] = TasksJson(conversationId);
            snapshot["dispatches"] = DispatchReferences(conversationId, messages);
            return snapshot;
        }
        catch
        {
            lock (_gate)
                if (_subscriptions.TryGetValue(peer, out var mine)) mine.Remove(conversationId);
            throw;
        }
    }

    private void FinishOpening(string peer, string conversationId)
    {
        List<(string Event, JsonNode Data)>? pending;
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(peer, out var mine) || !mine.TryGetValue(conversationId, out var subscription))
                return;
            pending = subscription.Pending;
            subscription.Pending = null;
            foreach (var (ev, data) in pending ?? []) PushTo(peer, conversationId, ev, data);
        }
    }

    private JsonObject Close(string peer, JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(peer, out var mine)) mine.Remove(conversationId);
            if (_agentWatches.TryGetValue(peer, out var watch) && watch.ConversationId == conversationId)
                _agentWatches.Remove(peer);
        }
        return new JsonObject();
    }

    private async Task<JsonObject> OlderAsync(JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        var before = Text(args, "before") ?? throw new RemoteError("bad_request", "缺少历史消息位置");
        var limit = Math.Clamp(Int(args, "limit") ?? 30, 1, 60);
        var rows = await Task.Run(() => _messages.List(conversationId)).ConfigureAwait(false);
        var end = rows.ToList().FindIndex(row => row.Id == before);
        var (messages, hasOlder) = end < 0 ? (new JsonArray(), false) : Page(rows, end, limit, new MessageProjector(this, conversationId, () => rows));
        return new JsonObject { ["messages"] = messages, ["hasOlder"] = hasOlder,
            ["dispatches"] = DispatchReferences(conversationId, messages) };
    }

    private async Task<JsonObject> FullAsync(JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        var messageId = Text(args, "messageId") ?? throw new RemoteError("bad_request", "缺少消息标识");
        var row = await Task.Run(() => _messages.Get(messageId)).ConfigureAwait(false);
        if (row is null || row.ConversationId != conversationId)
            throw new RemoteError("not_found", "消息不存在");
        return new JsonObject
        {
            ["message"] = new MessageProjector(this, conversationId, () => _messages.List(conversationId))
                .Message(row, RemoteProjection.Detail.Full)
        };
    }

    /// <summary>Newest first until the budget is spent, then previews for the rest.</summary>
    private static (JsonArray Messages, bool HasOlder) Page(IReadOnlyList<MessageRow> rows, int end, int limit,
        MessageProjector projector)
    {
        var start = Math.Max(0, end - limit);
        var items = new List<JsonObject>();
        var used = 0;
        for (var i = end - 1; i >= start; i--)
        {
            var detail = used > RemoteProjection.SnapshotBudget ? RemoteProjection.Detail.Compact : RemoteProjection.Detail.Normal;
            var item = projector.Message(rows[i], detail);
            used += RemoteProjection.Size(item);
            items.Add(item);
        }
        items.Reverse();
        return (new JsonArray(items.Select(item => (JsonNode)item).ToArray()), start > 0);
    }

    private async Task<ConversationInfo> DescribeAsync(string conversationId)
    {
        ConversationInfo? info = null;
        await _onUi(() =>
        {
            var stored = _chat.ReadStoredConversation(conversationId);
            var row = stored?.Row ?? _conversations.Get(conversationId);
            if (row is not { DeletedAt: null }) throw new RemoteError("not_found", "对话不存在");
            if (!_composer.RemoteConversationAllowed(row)) throw AccessDenied();
            var readOnly = stored is null ? "对话模型不可用"
                : stored.Provider is not IAgentRunProvider ? "此对话不支持远程操作"
                : stored.IsAtmosphereMode ? "角色扮演对话仅支持在电脑端继续"
                : null;
            var pendingQuestions = _userQuestions?.GetPendingCount(conversationId) ?? 0;
            var busy = _composer.IsConversationBusy(conversationId) || pendingQuestions > 0;
            var settings = readOnly is null ? _composer.DescribeRemoteSettings(conversationId) : null;
            info = new ConversationInfo(new JsonObject
            {
                ["id"] = conversationId,
                ["parentId"] = row.ParentId,
                ["title"] = TitleOf(row),
                ["modelLabel"] = ChatViewModel.MessageModelLabel(stored?.Provider, settings?.Model ?? stored?.Model) ?? row.ModelId,
                ["providerLabel"] = settings?.Provider.DisplayName ?? stored?.Provider.DisplayName,
                ["projectName"] = _chat.Projects?.Find(row.ProjectId)?.Name,
                ["projectId"] = row.ProjectId,
                ["busy"] = busy,
                ["pendingQuestions"] = pendingQuestions,
                ["pendingInputs"] = PendingInputsJson(conversationId),
                ["queueDefault"] = _composer.QueueDuringTaskByDefault,
                ["readOnly"] = readOnly,
                ["settings"] = SettingsJson(settings)
            }, busy);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return info!;
    }

    private static string TitleOf(ConversationRow row) => string.IsNullOrWhiteSpace(row.Title) ? "新对话" : row.Title.Trim();

    private bool HasSubscribers(string conversationId)
    {
        lock (_gate) return _subscriptions.Values.Any(mine => mine.ContainsKey(conversationId));
    }

    private void Push(string conversationId, string ev, JsonNode data)
    {
        List<string> peers;
        lock (_gate)
            peers = _subscriptions.Where(p => p.Value.ContainsKey(conversationId)).Select(p => p.Key).ToList();
        foreach (var peer in peers) PushTo(peer, conversationId, ev, data.DeepClone());
    }

    private void PushTo(string peer, string conversationId, string ev, JsonNode data)
    {
        long seq;
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(peer, out var mine) || !mine.TryGetValue(conversationId, out var subscription))
                return;
            if (subscription.Pending is { } pending)
            {
                pending.Add((ev, data));
                return;
            }
            seq = ++subscription.Seq;
            // Queue in sequence order even when the write pump and state tick race.
            SendToPeer(peer, new JsonObject
            {
                ["v"] = Protocol, ["ev"] = ev, ["conversationId"] = conversationId, ["seq"] = seq, ["data"] = data
            });
        }
    }

    /// <summary>Translate a committed coordinator transition into v1 events. This
    /// may run on a tool/timer thread: it never calls the UI composer. Only capable
    /// subscriptions get question events, so an old phone cannot consume their seq.
    /// State and the directory still change for everyone, independently of answers.</summary>
    private void OnUserQuestionChanged(UserQuestionChange change)
    {
        if (_disposed) return;
        if (change.Pending is { } pending)
        {
            lock (_gate) _busy[pending.ConversationId] = true;
            PushQuestions(pending.ConversationId, "question", UserQuestionWire.QuestionEventData(change));
        }
        else if (change.Resolution is { } resolution)
        {
            PushQuestions(change.ConversationId, "question_resolved", UserQuestionWire.ResolutionEventData(change));
        }
        bool busy;
        lock (_gate) busy = _busy.GetValueOrDefault(change.ConversationId);
        Push(change.ConversationId, "state", StateJson(change.ConversationId, busy));
        MarkStateSyncNeeded();
        ScheduleList(TimeSpan.Zero);
    }

    private void PushQuestions(string conversationId, string ev, JsonNode data)
    {
        List<string> peers;
        lock (_gate)
            peers = _subscriptions.Where(p => p.Value.TryGetValue(conversationId, out var subscription)
                    && subscription.UserQuestionsV1)
                .Select(p => p.Key).ToList();
        foreach (var peer in peers) PushTo(peer, conversationId, ev, data.DeepClone());
    }

    /// <summary>Messages written to conversations someone is watching, sent as they
    /// are stored. A reply being written is checkpointed about once a second, so
    /// that is how often the phone sees it grow.</summary>
    private async Task WritePumpAsync(CancellationToken ct)
    {
        var reader = _writes.Reader;
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                // Several writes of one message since the last pass collapse into one read.
                var batch = new Dictionary<string, string>(StringComparer.Ordinal);
                while (reader.TryRead(out var write)) batch[write.MessageId] = write.ConversationId;
                foreach (var (messageId, conversationId) in batch)
                {
                    if (!HasSubscribers(conversationId)) continue;
                    try
                    {
                        if (_messages.Get(messageId) is not { } row) continue;
                        Push(conversationId, "upsert",
                            new MessageProjector(this, conversationId, () => _messages.List(conversationId)).Message(row));
                        TrackExternalAgents(conversationId, [row], live: true);
                    }
                    catch (Exception ex) { Log($"project: {ex.Message}"); }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Republishes the list, and tells phones watching the conversation its
    /// title, which changes once after the first answer when it is generated.</summary>
    private void OnConversationChanged(string conversationId)
    {
        ScheduleList(ListDebounce);
        if (!HasSubscribers(conversationId)) return;
        try
        {
            if (_conversations.Get(conversationId) is { DeletedAt: null } row)
                Push(conversationId, "state", new JsonObject { ["title"] = TitleOf(row) });
        }
        catch (Exception ex) { Log($"title: {ex.Message}"); }
    }

    private void OnConversationRewritten(string conversationId)
    {
        lock (_gate)
        {
            _externalAgents.Remove(conversationId);
            _workHistory.Remove(conversationId);
        }
        if (HasSubscribers(conversationId)) Push(conversationId, "reset", new JsonObject());
        ScheduleList(ListDebounce);
    }

    /// <summary>
    /// Sleep until a change, then batch at the normal one-second cadence.
    /// Keep ticking while transfers, pairing deadlines or live tasks need it.
    /// </summary>
    private async Task StateTickAsync(CancellationToken ct)
    {
        var watched = new HashSet<string>(StringComparer.Ordinal);
        var now = new Dictionary<string, bool>(StringComparer.Ordinal);
        while (!ct.IsCancellationRequested)
        {
            bool pending;
            lock (_gate)
            {
                pending = _uploads.Count != 0
                    || _anonLink.Run is not null && (_anonRoom is { Active: not null } or { Confirm: not null }
                        || _anonymousSessions.Values.Any(session => !session.Ready))
                    || CombinedState() == RemoteControlState.Online
                        && (_agentWatches.Count != 0 || _remoteTurns.Count != 0 || _watchingRunningTasks);
            }
            try
            {
                if (!pending) await _stateChanges.Reader.WaitToReadAsync(ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            var dirty = _stateChanges.Reader.TryRead(out _);
            SweepUploads();
            if (AnonymousRunning) AnonSweep();
            if (State != RemoteControlState.Online) continue;
            var checkList = dirty || _composerSending || _backgroundStreams is null || _backgroundStreams.ActiveTaskCount > 0;
            watched.Clear();
            lock (_gate)
            {
                foreach (var mine in _subscriptions.Values) watched.UnionWith(mine.Keys);
                foreach (var id in _busy.Keys)
                    if (!_listed.Contains(id) && !watched.Contains(id)) _busy.Remove(id);
                checkList |= _remoteTurns.Count > 0 || _busy.ContainsValue(true);
            }
            PushTaskChanges(watched, dirty);
            PushAgentActivity();

            // Active turns, subscriptions and stream transitions signal changes.
            // An idle phone viewing a conversation needs no UI-thread round trip.
            if (!checkList) continue;
            lock (_gate) watched.UnionWith(_listed);
            if (watched.Count == 0) continue;

            now.Clear();
            try
            {
                await _onUi(() =>
                {
                    foreach (var id in watched)
                        now[id] = _composer.IsConversationBusy(id) || _userQuestions?.GetPending(id) is not null;
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                MarkStateSyncNeeded();
                Log($"state: {ex.Message}");
                continue;
            }

            var listChanged = false;
            foreach (var (id, busy) in now)
            {
                bool changed;
                bool listed;
                lock (_gate)
                {
                    changed = !_busy.TryGetValue(id, out var before) || before != busy;
                    _busy[id] = busy;
                    listed = _listed.Contains(id);
                }
                if (!changed) continue;
                listChanged |= listed;
                if (HasSubscribers(id)) Push(id, "state", StateJson(id, busy));
            }
            if (listChanged) ScheduleList(TimeSpan.Zero);
        }
    }

    private JsonObject StateJson(string conversationId, bool busy)
    {
        var pendingQuestions = _userQuestions?.GetPendingCount(conversationId) ?? 0;
        return new JsonObject
        {
            ["busy"] = busy || pendingQuestions > 0,
            ["pendingApprovals"] = ApprovalsFor(conversationId).Count,
            ["pendingQuestions"] = pendingQuestions
        };
    }

    // ---- operations -----------------------------------------------------------

    private Task<JsonObject> SendAsync(string pairId, JsonObject args)
    {
        var questionsV1 = UserQuestionWire.DeclaresV1(args);
        return RunMessageAsync(pairId, RequiredConversation(args), args,
            (conversationId, text, attachments) => _composer.SendFromRemote(
                conversationId, text, attachments, userQuestionsV1: questionsV1, followUp: Bool(args, "followUp") == true));
    }

    /// <summary>A conversation the phone drafted, started with its first message. The
    /// phone names it, so a retry after a lost reply finds the journal entry and the
    /// conversation the first attempt made, rather than making a second one.</summary>
    private async Task<JsonObject> CreateAsync(string pairId, JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        if (!IsConversationId(conversationId)) throw new RemoteError("bad_request", "对话标识无效");
        var questionsV1 = UserQuestionWire.DeclaresV1(args);
        var reply = await RunMessageAsync(pairId, conversationId, args,
            (id, text, attachments) => _composer.CreateFromRemote(
                id, Text(args, "providerId"), Text(args, "modelId"), Text(args, "personaId"), RegisteredProject(Text(args, "projectId")),
                Bool(args, "network"), Bool(args, "thinking"), Text(args, "effort"), text, attachments,
                questionsV1, ModeOf(Text(args, "approvalMode")), Bool(args, "plan") == true)).ConfigureAwait(false);
        reply["conversationId"] = conversationId;
        ScheduleList(TimeSpan.Zero);
        return reply;
    }

    private static bool IsConversationId(string id) =>
        id.Length is > 5 and <= 64 && id.StartsWith("chat_", StringComparison.Ordinal)
        && id.All(c => c is '_' or >= '0' and <= '9' or >= 'a' and <= 'z');

    /// <summary>
    /// The settings a new conversation would start with on this desktop, for the model
    /// and persona the phone picked, and the personas and projects it may pick from.
    /// </summary>
    private async Task<JsonObject> NewDefaultsAsync(JsonObject args)
    {
        JsonObject? reply = null;
        string? historyProvider = null;
        await _onUi(() =>
        {
            var personaId = Text(args, "personaId");
            var settings = _composer.DescribeNewRemoteConversation(Text(args, "providerId"), Text(args, "modelId"), personaId)
                           ?? throw new RemoteError("not_found", "该模型不能在电脑上新建对话");
            if (settings.Provider is ExternalAgentProvider && Bool(args, "agentHistory") == true)
                historyProvider = settings.Provider.Id;
            var personas = settings.AgentApproval is null ? _chat.RemotePersonas() : [];
            var picked = _chat.DraftConversation(string.Empty, settings.Provider.Id, settings.Model.Id, personaId)?.Persona;
            // As in the composer: a project is offered only to a model that can use its files.
            var projects = settings.Model.SupportsToolCalling || settings.AgentApproval is not null ? _chat.Projects?.Projects : null;
            reply = new JsonObject
            {
                ["settings"] = SettingsJson(settings),
                ["personaId"] = picked?.Id,
                ["personas"] = new JsonArray(personas.Select(p => (JsonNode)new JsonObject
                {
                    ["id"] = p.Id,
                    ["name"] = p.Name,
                    ["preview"] = p.Preview
                }).ToArray()),
                ["projects"] = new JsonArray((projects ?? []).Select(p => (JsonNode)new JsonObject
                {
                    ["id"] = p.Id,
                    ["name"] = p.Name
                }).ToArray())
            };
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        // The shared directory spans all providers and only contains display names.
        // Send project identities only on the paired channel, never workspace paths.
        if (historyProvider is not null)
        {
            var rows = await Task.Run(() => _conversations.ListRecentForProviders([historyProvider], 200, _composer.RemoteProviderAllowed)).ConfigureAwait(false);
            var alerts = _conversations.DispatchAlerts(allowed: DispatchProviderAllowed);
            reply!["agentHistory"] = new JsonArray(rows.Select(row => (JsonNode)new JsonObject
            {
                ["id"] = row.Id,
                ["title"] = TitleOf(row),
                ["parentId"] = row.ParentId,
                ["childState"] = alerts.GetValueOrDefault(row.Id),
                ["projectId"] = row.ProjectId,
                ["updatedAtMs"] = row.UpdatedAt
            }).ToArray());
        }
        return reply!;
    }

    /// <summary>Runs one message from a phone at most once per command id.</summary>
    private async Task<JsonObject> RunMessageAsync(
        string pairId,
        string conversationId,
        JsonObject args,
        Func<string, string, IReadOnlyList<Attachment>, RemoteSendOutcome> run)
    {
        var text = Text(args, "text") ?? string.Empty;
        var commandId = Text(args, "cmdId") ?? throw new RemoteError("bad_request", "缺少命令标识");
        if (text.Length > 100_000) throw new RemoteError("too_large", "消息长度超出限制");
        HashSet<string> uploadIds;
        List<Attachment> attachments;
        // Replay before checking transient state or already-consumed attachments.
        lock (_journal)
        {
            if (_journal.Read(conversationId, commandId) is { } earlier)
            {
                return earlier.Succeeded switch
                {
                    true => new JsonObject { ["status"] = "duplicate" },
                    null => throw new RemoteError("interrupted", "电脑端处理已中断，重发前请检查对话记录"),
                    false => throw new RemoteError("refused", earlier.Error ?? "消息未处理")
                };
            }
            if (_userQuestions?.GetPending(conversationId) is not null)
                throw new RemoteError("question_pending", "请先在电脑或支持问答的手机上处理待答问题");
            (uploadIds, attachments) = StagedAttachments(pairId, conversationId, args);
            _journal.Write(conversationId, commandId, new RemoteCommandJournal.Entry(null, null));
        }

        RemoteSendOutcome? outcome = null;
        try
        {
            await _onUi(() =>
            {
                CheckAccess(args);
                outcome = run(conversationId, text, attachments);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch (RemoteSendRefusedException refused)
        {
            // A question may have appeared while dispatching to the UI thread.
            if (refused.Code == "question_pending")
                _journal.RemovePending(conversationId, commandId);
            else
                _journal.Write(conversationId, commandId, new RemoteCommandJournal.Entry(false, refused.Message));
            throw new RemoteError(refused.Code, refused.Message);
        }
        catch (Exception ex)
        {
            _journal.Write(conversationId, commandId, new RemoteCommandJournal.Entry(false, ex.Message));
            throw;
        }
        _journal.Write(conversationId, commandId, new RemoteCommandJournal.Entry(true, null));
        // Consumed only once sent: a refused message can go again with the same files.
        DropUploads(upload => uploadIds.Contains(upload.Id));
        TrackRemoteTurn(conversationId, outcome!.Completion);
        Log($"send {conversationId}: {outcome.Status}");
        return new JsonObject
        {
            ["status"] = outcome.Status switch
            {
                RemoteSendStatus.Started => "started",
                RemoteSendStatus.Queued => "queued",
                _ => "steered"
            },
            ["messageId"] = outcome.MessageId
        };
    }

    private void TrackRemoteTurn(string conversationId, Task completion)
    {
        lock (_gate) _remoteTurns[conversationId] = _remoteTurns.GetValueOrDefault(conversationId) + 1;
        MarkStateSyncNeeded();
        completion.ContinueWith(_ =>
        {
            lock (_gate)
            {
                var left = _remoteTurns.GetValueOrDefault(conversationId) - 1;
                if (left <= 0) _remoteTurns.Remove(conversationId);
                else _remoteTurns[conversationId] = left;
            }
            MarkStateSyncNeeded();
        }, TaskScheduler.Default);
    }

    private async Task<JsonObject> StopTurnAsync(JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        var stopped = false;
        await _onUi(() =>
        {
            CheckAccess(args);
            if (Text(args, "requestId") is { } requestId)
            {
                stopped = _composer.StopApprovalTurn(conversationId, requestId);
                if (!stopped) throw new RemoteError("resolved", "审批已处理");
            }
            else stopped = _composer.StopConversation(conversationId, remote: true);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return new JsonObject { ["stopped"] = stopped };
    }

    // ---- attachments ----------------------------------------------------------

    /// <summary>
    /// A file a phone is sending in pieces, then, once checked, the attachment it
    /// became, held until a <c>send</c> uses it. Requests from one phone run one at a
    /// time, so only the sweep competes with them; it takes the same lock.
    /// </summary>
    private sealed class Upload
    {
        public required string Id { get; init; }
        public required string PairId { get; init; }
        public required string Peer { get; init; }
        public required string ConversationId { get; init; }
        /// <summary>The model and persona of a conversation still being drafted on the
        /// phone; the conversation does not exist until its first message.</summary>
        public JsonObject? Draft { get; init; }
        public required string Name { get; init; }
        public required long Size { get; init; }
        public required string Sha256 { get; init; }
        public required string PartPath { get; init; }
        public FileStream? Stream;
        public IncrementalHash? Hash;
        public long Received;
        public int NextIndex;
        public Attachment? Staged;
        public long TouchedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private async Task<JsonObject> UploadBeginAsync(string peer, string pairId, JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        var name = UploadName(Text(args, "name"));
        var mime = Text(args, "mime") ?? string.Empty;
        var size = Long(args, "size") ?? throw new RemoteError("bad_request", "缺少文件大小");
        var sha256 = Text(args, "sha256")?.ToLowerInvariant();
        if (sha256 is not { Length: 64 } || !sha256.All(Uri.IsHexDigit))
            throw new RemoteError("bad_request", "缺少文件摘要");
        if (size <= 0) throw new RemoteError("empty", $"{name} 是空文件");
        if (size > MaxUploadBytes)
            throw new RemoteError("too_large", $"{name} 超过 {MaxUploadBytes / 1024 / 1024} MB，无法远程发送");

        // A conversation still being drafted is described by the model the phone picked.
        var draft = _conversations.Get(conversationId) is null
            ? new JsonObject
            {
                ["providerId"] = Text(args, "providerId"),
                ["modelId"] = Text(args, "modelId"),
                ["personaId"] = Text(args, "personaId")
            }
            : null;
        var settings = await DescribeForUploadAsync(conversationId, draft).ConfigureAwait(false);
        // What the name and type already decide is refused before the bytes travel.
        if (LooksLikeImage(mime, name))
        {
            if (!settings.AcceptsImages) throw new RemoteError("unsupported", "当前模型不支持图片，请切换到支持视觉的模型");
        }
        else if (AttachmentMime.ClassifyDocument(mime, name) == AttachmentDocumentKind.LegacyOffice)
        {
            throw new RemoteError("unsupported", $"{name} 是旧版 Office 格式，请另存为 .docx / .xlsx / .pptx 后发送");
        }

        var id = Guid.NewGuid().ToString("N");
        var upload = new Upload
        {
            Id = id,
            PairId = pairId,
            Peer = peer,
            ConversationId = conversationId,
            Draft = draft,
            Name = name,
            Size = size,
            Sha256 = sha256,
            PartPath = Path.Combine(_uploadDirectory, id + ".part")
        };
        Directory.CreateDirectory(_uploadDirectory);
        lock (_gate)
        {
            if (!PairingActive(peer, pairId, LinkOf(peer).Anonymous))
                throw new RemoteError("unpaired", "配对已失效，请重新配对");
            if (_uploads.Values.Count(u => u.PairId == pairId) >= MaxUploadsPerPhone)
                throw new RemoteError("too_many", "待发送的附件过多，请先发送或移除部分附件");
            upload.Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            try
            {
                upload.Stream = new FileStream(upload.PartPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch
            {
                upload.Hash.Dispose();
                throw;
            }
            _uploads[id] = upload;
        }
        MarkStateSyncNeeded();
        return new JsonObject { ["uploadId"] = id, ["chunkSize"] = UploadChunkBytes };
    }

    private JsonObject UploadChunk(string pairId, JsonObject args)
    {
        var upload = FindUpload(pairId, args);
        var index = Int(args, "index") ?? throw new RemoteError("bad_request", "缺少分片序号");
        var data = Text(args, "data") ?? throw new RemoteError("bad_request", "缺少分片数据");
        lock (upload)
        {
            if (upload.Staged is not null) throw new RemoteError("bad_request", "上传已完成");
            if (upload.Stream is null || upload.Hash is null)
                throw new RemoteError("not_found", "上传已失效，请重新发送该文件");
            // A piece sent again after its answer was lost.
            if (index < upload.NextIndex) return new JsonObject { ["received"] = upload.Received };
            if (index > upload.NextIndex) throw new RemoteError("out_of_order", "分片顺序错误，请重新发送该文件");

            byte[] bytes;
            try { bytes = Convert.FromBase64String(data); }
            catch (FormatException) { throw new RemoteError("bad_request", "分片数据无效"); }
            var last = upload.Received + bytes.Length == upload.Size;
            if (bytes.Length == 0 || bytes.Length > UploadChunkBytes || (!last && bytes.Length != UploadChunkBytes)
                || upload.Received + bytes.Length > upload.Size)
                throw new RemoteError("integrity", "分片大小与文件不符，请重新发送该文件");

            upload.Stream.Write(bytes);
            upload.Hash.AppendData(bytes);
            upload.Received += bytes.Length;
            upload.NextIndex++;
            upload.TouchedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return new JsonObject { ["received"] = upload.Received };
        }
    }

    private async Task<JsonObject> UploadEndAsync(string pairId, JsonObject args)
    {
        var upload = FindUpload(pairId, args);
        if (upload.Staged is { } done) return StagedJson(upload, done);

        try
        {
            lock (upload)
            {
                if (upload.Stream is null || upload.Hash is null)
                    throw new RemoteError("not_found", "上传已失效，请重新发送该文件");
                upload.Stream.Dispose();
                upload.Stream = null;
                var digest = Convert.ToHexStringLower(upload.Hash.GetHashAndReset());
                upload.Hash.Dispose();
                upload.Hash = null;
                if (upload.Received != upload.Size || digest != upload.Sha256)
                    throw new RemoteError("integrity", "文件校验失败，请重新发送");
            }
            var bytes = await File.ReadAllBytesAsync(upload.PartPath).ConfigureAwait(false);
            TryDelete(upload.PartPath);

            var settings = await DescribeForUploadAsync(upload.ConversationId, upload.Draft).ConfigureAwait(false);

            // The same gate as the attach button; the refusals are worded for a phone.
            var isImage = AttachmentMime.SniffImageMime(bytes) is not null;
            if (isImage && !settings.AcceptsImages)
                throw new RemoteError("unsupported", "当前模型不支持图片，请切换到支持视觉的模型");
            if (!isImage)
            {
                var kind = AttachmentMime.ClassifyDocument(null, upload.Name, bytes);
                if (kind == AttachmentDocumentKind.LegacyOffice)
                    throw new RemoteError("unsupported", $"{upload.Name} 是旧版 Office 格式，请另存为 .docx / .xlsx / .pptx 后发送");
                if (kind == AttachmentDocumentKind.Opaque && !settings.AcceptsOpaqueFiles)
                    throw new RemoteError("unsupported", $"无法从 {upload.Name} 中提取文字，此类文件需在电脑上开启 Python 工具");
            }
            var capabilities = new AttachmentIntakeCapabilities(settings.AcceptsImages, settings.AcceptsOpaqueFiles);
            var intake = await Task.Run(() => AttachmentIntake.FromBytes(bytes, upload.Name, capabilities)).ConfigureAwait(false);
            var attachment = intake.Attachment ?? throw new RemoteError("unsupported", intake.Error ?? "无法添加该附件");

            lock (upload)
            {
                upload.Staged = attachment;
                upload.TouchedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            Log($"upload {attachment.Kind}: {bytes.Length} bytes");
            return StagedJson(upload, attachment);
        }
        catch
        {
            DropUploads(u => u == upload);
            throw;
        }
    }

    private async Task<RemoteConversationSettings> DescribeForUploadAsync(string conversationId, JsonObject? draft)
    {
        RemoteConversationSettings? settings = null;
        await _onUi(() =>
        {
            settings = draft is null
                ? _composer.DescribeRemoteSettings(conversationId)
                : _composer.DescribeNewRemoteConversation(Text(draft, "providerId"), Text(draft, "modelId"), Text(draft, "personaId"));
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return settings ?? throw new RemoteError("unsupported", "此对话不支持远程操作");
    }

    private static JsonObject StagedJson(Upload upload, Attachment attachment) => new()
    {
        ["attachmentId"] = upload.Id,
        ["kind"] = attachment.Kind == AttachmentKind.Image ? "image" : "file",
        ["name"] = upload.Name,
        ["size"] = attachment.Bytes.Length
    };

    private JsonObject UploadCancel(string pairId, JsonObject args)
    {
        var id = Text(args, "uploadId");
        DropUploads(upload => upload.Id == id && upload.PairId == pairId);
        return new JsonObject();
    }

    private Upload FindUpload(string pairId, JsonObject args)
    {
        var id = Text(args, "uploadId") ?? throw new RemoteError("bad_request", "缺少上传标识");
        lock (_gate)
        {
            if (_uploads.TryGetValue(id, out var upload) && upload.PairId == pairId) return upload;
        }
        throw new RemoteError("not_found", "上传已失效，请重新发送该文件");
    }

    /// <summary>The finished uploads a <c>send</c> names, in the order it names them.</summary>
    private (HashSet<string> Ids, List<Attachment> Attachments) StagedAttachments(
        string pairId, string conversationId, JsonObject args)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var attachments = new List<Attachment>();
        if (args["attachments"] is not JsonArray list) return (ids, attachments);
        if (list.Count > MaxAttachmentsPerMessage) throw new RemoteError("too_many", "附件数量超出限制");
        lock (_gate)
        {
            foreach (var item in list)
            {
                var id = item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
                if (id is null || !ids.Add(id)) continue;
                if (!_uploads.TryGetValue(id, out var upload) || upload.PairId != pairId
                    || upload.ConversationId != conversationId || upload.Staged is not { } attachment)
                    throw new RemoteError("not_found", "附件已失效，请重新添加");
                attachments.Add(attachment);
            }
        }
        return (ids, attachments);
    }

    /// <summary>Stalled uploads and attachments never sent are let go.</summary>
    private void SweepUploads()
    {
        lock (_gate) if (_uploads.Count == 0) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        DropUploads(upload => now - upload.TouchedAtMs >
            (upload.Staged is null ? UploadIdle : StagedLifetime).TotalMilliseconds);
    }

    private void DropUploads(Func<Upload, bool> which)
    {
        List<Upload> dropped;
        lock (_gate)
        {
            if (_uploads.Count == 0) return;
            dropped = _uploads.Values.Where(which).ToList();
            foreach (var upload in dropped) _uploads.Remove(upload.Id);
        }
        foreach (var upload in dropped)
        {
            lock (upload)
            {
                upload.Stream?.Dispose();
                upload.Stream = null;
                upload.Hash?.Dispose();
                upload.Hash = null;
            }
            TryDelete(upload.PartPath);
        }
    }

    /// <summary>Pieces left behind by a crash or a quit mid-upload.</summary>
    private void ClearUploadDirectory()
    {
        try
        {
            if (!Directory.Exists(_uploadDirectory)) return;
            foreach (var file in Directory.EnumerateFiles(_uploadDirectory, "*.part")) TryDelete(file);
        }
        catch (Exception) { /* Swept again on the next start. */ }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception) { /* A leftover piece is cleared on the next start. */ }
    }

    private static string UploadName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(Path.GetFileName((name ?? string.Empty).Replace('\\', '/'))
            .Where(c => !char.IsControl(c) && Array.IndexOf(invalid, c) < 0).ToArray()).Trim();
        if (safe.Length == 0) safe = $"附件_{DateTime.Now:HHmmss}";
        return safe.Length <= 120 ? safe : safe[..120];
    }

    private static bool LooksLikeImage(string mime, string name) =>
        mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
        || Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp"
            or ".heic" or ".heif" or ".avif" or ".tif" or ".tiff";

    // ---- model and switches ---------------------------------------------------

    private async Task<JsonObject> ModelsAsync(JsonObject args)
    {
        var conversationId = Text(args, "conversationId");
        var groups = new JsonArray();
        await _onUi(() =>
        {
            foreach (var group in _composer.RemoteModelChoices(conversationId).GroupBy(choice => choice.Provider.Id))
            {
                var provider = group.First().Provider;
                groups.Add(new JsonObject
                {
                    ["providerId"] = provider.Id,
                    ["provider"] = provider.DisplayName,
                    ["family"] = Family(provider),
                    ["models"] = new JsonArray(group.Select(choice => (JsonNode)new JsonObject
                    {
                        ["id"] = choice.Model.Id,
                        ["label"] = choice.Model.DisplayName
                    }).ToArray())
                });
            }
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        var disabled = new JsonArray();
        if (conversationId is null)
            foreach (var id in ExternalAgents.All.Select(agent => agent.Id))
                if (!_composer.RemoteProviderAllowed(id)) disabled.Add(ExternalAgents.NameOfProvider(id));
        return new JsonObject { ["groups"] = groups, ["disabledAgents"] = disabled };
    }

    private async Task<JsonObject> ConfigureAsync(JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        JsonObject? settings = null;
        try
        {
            await _onUi(() =>
            {
                CheckAccess(args);
                _composer.ConfigureFromRemote(
                    conversationId, Text(args, "providerId"), Text(args, "modelId"),
                    Bool(args, "network"), Bool(args, "thinking"), Text(args, "effort"));
                settings = SettingsJson(_composer.DescribeRemoteSettings(conversationId));
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch (RemoteSendRefusedException refused)
        {
            throw new RemoteError(refused.Code, refused.Message);
        }
        if (settings is not null) Push(conversationId, "settings", settings.DeepClone());
        ScheduleList(ListDebounce);
        return new JsonObject { ["settings"] = settings };
    }

    /// <summary>Runs on the UI thread, where the composer raised the change.</summary>
    private void PushSettingsOnScreen()
    {
        if (_chat.ConversationId is not { } conversationId || !HasSubscribers(conversationId)) return;
        try
        {
            if (SettingsJson(_composer.DescribeRemoteSettings(conversationId)) is { } settings)
                Push(conversationId, "settings", settings);
        }
        catch (Exception ex) { Log($"settings: {ex.Message}"); }
    }

    /// <summary>Runs on the UI thread.</summary>
    private List<string> WatchedConversations()
    {
        lock (_gate) return _subscriptions.Values.SelectMany(mine => mine.Keys).Distinct(StringComparer.Ordinal).ToList();
    }

    private void OnProvidersChanged(object? sender, EventArgs e)
    {
        if (WatchedConversations().Count == 0) return;
        _ = PushSettingsToAllAsync();
    }

    private async Task PushSettingsToAllAsync()
    {
        try { await _onUi(() => { PushSettingsToAll(); return Task.CompletedTask; }).ConfigureAwait(false); }
        catch (Exception ex) { Log($"settings: {ex.Message}"); }
    }

    private void PushSettingsToAll()
    {
        foreach (var conversationId in WatchedConversations())
        {
            try
            {
                if (SettingsJson(_composer.DescribeRemoteSettings(conversationId)) is { } settings)
                    Push(conversationId, "settings", settings);
            }
            catch (Exception ex) { Log($"settings: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Sets the approval mode of the conversation when it runs on an external agent, and
    /// the app-wide one otherwise, as the composer's mode menu does. Full access is
    /// confirmed on the remote client before it is sent; automatic review needs a review model.
    /// </summary>
    private async Task<JsonObject> ApprovalModeAsync(JsonObject args)
    {
        var mode = ModeOf(Text(args, "mode")) ?? throw new RemoteError("bad_request", "未知的审批模式");
        JsonObject? approval = null;
        await _onUi(() =>
        {
            ToolPermissionMode? ceiling = null;
            if (args.ContainsKey("conversationId"))
            {
                var id = RequiredConversation(args);
                CheckAccess(args);
                var settings = _composer.DescribeRemoteSettings(id)
                    ?? throw new RemoteError("not_found", "对话不存在或 Agent 不可用");
                ceiling = settings.Ceiling;
                if (mode != AgentDispatch.Limit(mode, ceiling))
                    throw new RemoteError("bad_request", "不能超过主对话的审批权限");
                if (settings.AgentApproval is not null)
                {
                    mode = _composer.SetAgentApprovalFromRemote(id, mode);
                    approval = AgentApprovalJson(mode, settings);
                    return Task.CompletedTask;
                }
                if (ceiling is null || Bool(args, "limited") != true)
                    throw new RemoteError("bad_request", "该对话使用全局审批模式");
            }
            if (mode == ToolPermissionMode.AutoReview && !AutoReviewSelectable)
                throw new RemoteError("no_reviewer", _composer.ReviewModelMissingText);
            _composer.SetAppApprovalMode(mode);
            approval = ApprovalJson(true, ceiling);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        Log($"approval mode {mode} by remote");
        return new JsonObject { ["approval"] = approval };
    }

    private static string ModeName(ToolPermissionMode mode) => mode switch
    {
        ToolPermissionMode.FullAccess => "full",
        ToolPermissionMode.AutoReview => "auto",
        _ => "approval"
    };

    /// <summary>The mode of one conversation. Its agent brings its own reviewer.
    /// Clients that know <c>scope</c> show it regardless; the others would switch
    /// the whole desktop's mode from here, so to them it reads as hidden.</summary>
    private static JsonObject AgentApprovalJson(ToolPermissionMode mode, RemoteConversationSettings settings) => new()
    {
        ["visible"] = false,
        ["mode"] = ModeName(mode),
        ["autoSelectable"] = settings.AutoAvailable && settings.Ceiling != ToolPermissionMode.Approval,
        ["fullSelectable"] = settings.Ceiling is null or ToolPermissionMode.FullAccess,
        ["manualHint"] = (settings.Provider as ExternalAgentProvider)?.ManualHint,
        ["fullHint"] = (settings.Provider as ExternalAgentProvider)?.FullHint,
        ["scope"] = "conversation"
    };

    private JsonObject ApprovalJson(bool visible, ToolPermissionMode? ceiling) => new()
    {
        ["visible"] = visible,
        ["limited"] = ceiling is not null,
        ["mode"] = ModeName(AgentDispatch.Limit(_composer.AppApprovalMode, ceiling)),
        ["reviewModel"] = _composer.ReviewModelLabel,
        ["reviewMissing"] = _composer.IsAppReviewModelMissing ? _composer.ReviewModelMissingText : null,
        ["autoSelectable"] = ceiling != ToolPermissionMode.Approval && AutoReviewSelectable,
        ["fullSelectable"] = ceiling is null or ToolPermissionMode.FullAccess
    };

    private bool AutoReviewSelectable =>
        !_composer.IsAppReviewModelMissing || _composer.AppApprovalMode == ToolPermissionMode.AutoReview;

    private JsonObject? SettingsJson(RemoteConversationSettings? settings) => settings is null ? null : new JsonObject
    {
        ["providerId"] = settings.Provider.Id,
        ["modelId"] = settings.Model.Id,
        ["model"] = settings.Model.DisplayName,
        ["provider"] = settings.Provider.DisplayName,
        ["family"] = Family(settings.Provider),
        ["agentControls"] = settings.AgentApproval is not null,
        ["plan"] = settings.Plan,
        ["planAvailable"] = settings.PlanAvailable,
        ["canRetry"] = settings.CanRetry,
        ["canBranch"] = settings.CanBranch,
        ["network"] = new JsonObject { ["available"] = settings.NetworkAvailable, ["on"] = settings.NetworkOn },
        ["thinking"] = new JsonObject
        {
            ["toggle"] = settings.ThinkingToggle,
            ["on"] = settings.ThinkingOn,
            ["levels"] = new JsonArray(settings.EffortLevels.Select(level => (JsonNode?)JsonValue.Create(level)).ToArray()),
            ["effort"] = settings.Effort
        },
        ["attachments"] = new JsonObject
        {
            ["images"] = settings.AcceptsImages,
            ["files"] = settings.AcceptsOpaqueFiles
        },
        // Local tools, and so approvals, only run for models that call tools.
        ["approval"] = settings.AgentApproval is { } mode ? AgentApprovalJson(mode, settings)
            : ApprovalJson(settings.Model.SupportsToolCalling, settings.Ceiling)
    };

    private static string Family(IChatProvider provider) =>
        provider.Kind == ProviderKind.ExternalAgent ? "agent" : provider.ToAppMode() == AppMode.Work ? "work" : "byok";

    /// <summary>Validate that this peer still has a capable subscription for this
    /// conversation, then hand raw answers to the same single coordinator the
    /// desktop uses. selectedLabels and source are never accepted from a client.</summary>
    private async Task<JsonObject> RespondOnUiAsync(string peer, JsonObject args, bool approval)
    {
        JsonObject? result = null;
        await _onUi(() =>
        {
            CheckAccess(args);
            result = approval ? Approve(args) : AnswerQuestion(peer, args);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return result!;
    }

    private JsonObject AnswerQuestion(string peer, JsonObject args)
    {
        var conversationId = RequiredConversation(args);
        var requestId = Text(args, "requestId");
        if (string.IsNullOrWhiteSpace(requestId)) throw new RemoteError("bad_request", "缺少问题请求标识");
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(peer, out var mine)
                || !mine.TryGetValue(conversationId, out var subscription)
                || !subscription.UserQuestionsV1)
                throw new RemoteError("not_subscribed", "请在支持问答的手机上重新打开此对话");
        }
        if (_userQuestions is null) throw new RemoteError("unsupported", "电脑端当前不支持交互式问答");
        var pending = _userQuestions.GetPending(conversationId);
        if (pending is null || pending.RequestId != requestId)
            throw new RemoteError("resolved", "该组问题已处理、已超时或请求不匹配");
        var answersNode = args["answers"] as JsonArray;
        if (!UserQuestionAnswerParser.TryParse(answersNode, out var answers, out var error))
            throw new RemoteError("bad_request", error ?? "答案格式无效");
        var outcome = _userQuestions.Submit(conversationId, requestId, answers, UserQuestionSource.Phone);
        if (outcome.Kind == UserQuestionSubmitKind.Invalid)
            throw new RemoteError("bad_request", outcome.Error ?? "请检查答案格式");
        if (outcome.Kind == UserQuestionSubmitKind.Resolved)
            throw new RemoteError("resolved", "该组问题已处理、已超时或已取消");
        _composer.MarkRemoteInput(conversationId);
        Log("question answered by remote");
        return new JsonObject { ["requestId"] = requestId, ["accepted"] = true };
    }

    // ---- approvals ------------------------------------------------------------

    private sealed class PendingApproval(RemoteControlHost host, RemoteApprovalPrompt prompt) : IRemoteApprovalTicket
    {
        public RemoteApprovalPrompt Prompt { get; } = prompt;
        public string? ParentId { get; } = host._conversations.Get(prompt.ConversationId)?.ParentId;
        public TaskCompletionSource<string> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> Answer => Tcs.Task;
        /// <summary>Asked by an external agent; answered through <see cref="AgentApprovalService"/>.</summary>
        public bool IsAgent { get; init; }
        public string? PhoneDecision { get; set; }
        public void SettleOnDesktop(string decision) => host.Resolve(this, decision, "desktop");
        public void Abandon() => host.Resolve(this, RemoteApprovalDecisions.Deny, "cancelled");
    }

    public IRemoteApprovalTicket? Offer(RemoteApprovalPrompt prompt, bool desktopVisible)
    {
        if (State != RemoteControlState.Online || !_phones.Any()) return null;
        bool wanted;
        lock (_gate) wanted = !desktopVisible || _remoteTurns.ContainsKey(prompt.ConversationId);
        wanted |= HasSubscribers(prompt.ConversationId)
            || _conversations.Get(prompt.ConversationId)?.ParentId is { } parent && HasSubscribers(parent);
        if (!wanted) return null;

        var pending = new PendingApproval(this, prompt);
        lock (_gate) _approvals[prompt.RequestId] = pending;
        Log($"approval offered {prompt.ToolName}");
        PushApproval(pending);
        Push(prompt.ConversationId, "state", StateJson(prompt.ConversationId, true));
        ScheduleList(TimeSpan.Zero);
        return pending;
    }

    private JsonObject Approve(JsonObject args)
    {
        var requestId = Text(args, "requestId") ?? throw new RemoteError("bad_request", "缺少审批标识");
        var decision = Text(args, "decision");
        PendingApproval? pending;
        lock (_gate) _approvals.TryGetValue(requestId, out pending);
        if (pending is null) throw new RemoteError("resolved", "审批已处理");
        if (!AllowedConversation(pending.Prompt.ConversationId)) throw AccessDenied();
        if (decision is null || !pending.Prompt.Options.Contains(decision))
            throw new RemoteError("bad_request", "不支持此审批选项");
        _composer.MarkRemoteInput(pending.Prompt.ConversationId);
        if (pending.IsAgent) AnswerAgent(pending, decision, Text(args, "note"));
        else Resolve(pending, decision, "phone");
        return new JsonObject();
    }

    private void Resolve(PendingApproval pending, string decision, string by)
    {
        lock (_gate)
        {
            if (!_approvals.Remove(pending.Prompt.RequestId)) return;
        }
        pending.Tcs.TrySetResult(decision);
        Log($"approval {decision} by {by}");
        foreach (var id in ApprovalTargets(pending))
        {
            Push(id, "resolved", new JsonObject
            {
                ["requestId"] = pending.Prompt.RequestId, ["decision"] = decision, ["by"] = by
            });
            PushApprovalState(id);
        }
        ScheduleList(TimeSpan.Zero);
    }

    private void PushApprovalState(string id)
    {
        bool busy;
        lock (_gate) busy = _busy.GetValueOrDefault(id);
        Push(id, "state", StateJson(id, busy));
    }

    private List<PendingApproval> ApprovalsFor(string conversationId)
    {
        List<PendingApproval> candidates;
        lock (_gate) candidates = _approvals.Values.Where(p => p.Prompt.ConversationId == conversationId || p.ParentId == conversationId).ToList();
        return candidates.Where(p => AllowedConversation(p.Prompt.ConversationId)).ToList();
    }

    private List<PendingApproval> TakeAllApprovals()
    {
        lock (_gate)
        {
            var all = _approvals.Values.Where(p => !p.IsAgent).ToList();
            foreach (var pending in all) _approvals.Remove(pending.Prompt.RequestId);
            return all;
        }
    }

    private IEnumerable<string> ApprovalTargets(PendingApproval approval)
    {
        if (!AllowedConversation(approval.Prompt.ConversationId)) yield break;
        yield return approval.Prompt.ConversationId;
        if (approval.ParentId is { } parent) yield return parent;
    }

    private JsonObject ApprovalFor(PendingApproval approval, string id)
    {
        var p = approval.Prompt;
        if (id == p.ConversationId) return PromptJson(p);
        var name = _conversations.Get(p.ConversationId)?.Title ?? "子任务";
        var json = PromptJson(p with { ConversationId = id, DisplayName = $"{name} · {p.DisplayName}" });
        json["sourceConversationId"] = p.ConversationId;
        json["sourceTitle"] = name;
        return json;
    }

    private void PushApproval(PendingApproval approval)
    {
        foreach (var id in ApprovalTargets(approval))
        {
            Push(id, "approval", ApprovalFor(approval, id));
            if (id != approval.Prompt.ConversationId) PushApprovalState(id);
        }
    }

    private static JsonObject PromptJson(RemoteApprovalPrompt prompt) => new()
    {
        ["requestId"] = prompt.RequestId,
        ["conversationId"] = prompt.ConversationId,
        ["kind"] = prompt.Kind,
        ["toolName"] = prompt.ToolName,
        ["displayName"] = prompt.DisplayName,
        ["summary"] = prompt.Summary,
        ["argumentsPreview"] = prompt.ArgumentsPreview,
        ["codePreview"] = prompt.CodePreview,
        ["resolvedPath"] = prompt.ResolvedPath,
        ["capabilities"] = new JsonArray(prompt.Capabilities.Select(c => (JsonNode)c).ToArray()),
        ["options"] = new JsonArray(prompt.Options.Select(o => (JsonNode)o).ToArray()),
        ["createdAtMs"] = prompt.CreatedAtMs,
        ["changes"] = prompt.Changes?.DeepClone(),
        ["sessionGrant"] = prompt.SessionGrant,
        ["clipped"] = prompt.Clipped,
        // Read back by the agent, which then tries something else instead of stopping.
        ["note"] = prompt.Kind.StartsWith("agent_", StringComparison.Ordinal)
    };

    // ---- conversation list ----------------------------------------------------

    private void ScheduleList(TimeSpan delay)
    {
        var due = DateTimeOffset.UtcNow.Add(delay).ToUnixTimeMilliseconds();
        long current;
        do
        {
            current = Interlocked.Read(ref _listDueAtMs);
            if (current != 0 && current <= due) return;
        } while (Interlocked.CompareExchange(ref _listDueAtMs, due, current) != current);
        // One pending wake is enough; the loop reads the due time when it runs.
        if (_listSignal.CurrentCount == 0) _listSignal.Release();
    }

    private async Task DirectoryLoopAsync(CancellationToken ct)
    {
        var lastContact = DateTimeOffset.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var due = Interlocked.Read(ref _listDueAtMs);
                var now = DateTimeOffset.UtcNow;
                if (due != 0 && due <= now.ToUnixTimeMilliseconds())
                {
                    Interlocked.CompareExchange(ref _listDueAtMs, 0, due);
                    await PublishListAsync(ct).ConfigureAwait(false);
                    lastContact = DateTimeOffset.UtcNow;
                }
                else if (AccountRunning && now - lastContact >= PingInterval)
                {
                    lastContact = now;
                    using var reply = await PostDirectoryAsync(
                        new JsonObject { ["kind"] = "ping", ["machineId"] = _machineId }, ct).ConfigureAwait(false);
                    // The phone removed this computer, or the record expired: publish again.
                    if (reply.RootElement.TryGetProperty("known", out var known) && known.ValueKind == JsonValueKind.False)
                    {
                        _accountLink.LastPublished = null;
                        ScheduleList(TimeSpan.Zero);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                lastContact = DateTimeOffset.UtcNow;
                Log($"directory: {ex.Message}");
                _accountLink.LastPublished = null;
                ScheduleList(TimeSpan.FromSeconds(10));
            }

            var dueAt = Interlocked.Read(ref _listDueAtMs);
            var deadline = AccountRunning ? (lastContact + PingInterval).ToUnixTimeMilliseconds() : long.MaxValue;
            if (dueAt != 0) deadline = Math.Min(deadline, dueAt);
            var wait = deadline == long.MaxValue ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromMilliseconds(Math.Clamp(deadline - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0, int.MaxValue));
            try { await _listSignal.WaitAsync(wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Publishes the list to each running link: in plain to the account
    /// directory, sealed under the directory key to the anonymous one.</summary>
    private async Task PublishListAsync(CancellationToken ct)
    {
        var account = AccountRunning;
        var anonymous = AnonymousRunning && _phones.AnonymousAny();
        if (!account && !anonymous) return;
        TaskCompletionSource? directoryReady;
        lock (_gate) directoryReady = _anonRoom?.DirectoryReady;
        var revision = Volatile.Read(ref _accessRevision);
        var providerIds = _providers.Providers.Where(p => p is IAgentRunProvider).Select(p => p.Id).ToArray();
        var (rows, alerts) = await Task.Run(() => (_conversations.ListRecentForProviders(providerIds, ListLimit, _composer.RemoteProviderAllowed),
            _conversations.DispatchAlerts(allowed: DispatchProviderAllowed)), ct).ConfigureAwait(false);
        var conversations = new JsonArray();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        await _onUi(() =>
        {
            foreach (var row in rows)
            {
                if (_providers.GetById(row.ProviderId ?? string.Empty) is not (IAgentRunProvider and var provider)) continue;
                var pendingQuestion = _userQuestions?.GetPending(row.Id);
                var busy = _composer.IsConversationBusy(row.Id) || pendingQuestion is not null;
                conversations.Add(new JsonObject
                {
                    ["id"] = row.Id,
                    ["parentId"] = row.ParentId,
                    ["dispatchAlert"] = alerts.GetValueOrDefault(row.Id),
                    ["title"] = TitleOf(row),
                    ["modelLabel"] = ChatViewModel.MessageModelLabel(provider, _providers.FindModel(provider.Id, row.ModelId ?? string.Empty)?.Model) ?? row.ModelId,
                    ["providerLabel"] = provider.DisplayName,
                    ["projectName"] = _chat.Projects?.Find(row.ProjectId)?.Name,
                    ["updatedAtMs"] = row.UpdatedAt,
                    ["busy"] = busy,
                    // The same prompt is visible in the parent. Only its own
                    // conversation contributes to device notifications.
                    ["pendingApprovals"] = ApprovalsFor(row.Id).Count(p => p.Prompt.ConversationId == row.Id),
                    ["pendingQuestions"] = pendingQuestion is null ? 0 : 1,
                    ["pendingQuestionId"] = pendingQuestion?.RequestId
                });
                listed.Add(row.Id);
                lock (_gate) _busy[row.Id] = busy;
            }
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        // SetAgentAccess schedules another publish. Discard a page built under old grants.
        if (revision != Volatile.Read(ref _accessRevision)) return;
        lock (_gate) _listed = listed;
        MarkStateSyncNeeded();

        if (anonymous)
        {
            try
            {
                await PublishAnonymousDirectoryAsync(conversations, ct).ConfigureAwait(false);
                directoryReady?.TrySetResult();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // Busy flags ride this blob now; a dropped upload (rate limit, network) must not stick.
                Log($"anon directory: {ex.Message}");
                ScheduleList(TimeSpan.FromSeconds(10));
            }
        }
        if (!account) return;
        var body = new JsonObject
        {
            ["kind"] = "put",
            ["machineId"] = _machineId,
            ["machineName"] = _machineName,
            ["appVersion"] = _appVersion,
            ["protocol"] = Protocol,
            ["conversations"] = conversations.DeepClone()
        };
        var json = body.ToJsonString();
        if (json == _accountLink.LastPublished)
        {
            using var _ = await PostDirectoryAsync(new JsonObject { ["kind"] = "ping", ["machineId"] = _machineId }, ct).ConfigureAwait(false);
            return;
        }
        using (await PostDirectoryAsync(body, ct).ConfigureAwait(false)) { }
        _accountLink.LastPublished = json;
    }

    private async Task<JsonDocument> PostDirectoryAsync(JsonObject body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _base + "/api/auth/agent_desktops.php")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        AttachAuth(request);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    // ---- helpers --------------------------------------------------------------

    private void AttachAuth(HttpRequestMessage request)
    {
        var jwt = _auth.CurrentJwt;
        if (string.IsNullOrEmpty(jwt)) throw new InvalidOperationException("Not signed in.");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
    }

    private static JsonObject ParseArgs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { throw new RemoteError("bad_request", "请求参数无效"); }
    }

    private static string RequiredConversation(JsonObject args) =>
        Text(args, "conversationId") is { Length: > 0 and <= 128 } id ? id : throw new RemoteError("bad_request", "缺少对话标识");

    private static string? Text(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static long? Long(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    private static int? Int(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static bool? Bool(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    private static void PruneJournal(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var cutoff = DateTime.UtcNow.AddDays(-7);
            foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
                if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
        }
        catch (Exception) { /* A leftover entry only costs a few bytes. */ }
    }

    private void Log(string line) => _log?.Invoke(line);
}
