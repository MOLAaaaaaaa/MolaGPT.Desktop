using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Models;
using MolaGPT.Core.Net;
using MolaGPT.Core.Runtime;
using MolaGPT.Presentation;
using MolaGPT.Storage;
using MolaGPT.Storage.Repositories;

namespace MolaGPT.Desktop.Services;

public sealed class CloudSyncService
{
    private const string Endpoint = "https://chatgpt.wljay.cn/v2/api/auth/sync.php";
    private const string TitleEndpoint = "https://chatgpt.wljay.cn/v2/api/auth/generateTitle.php";
    private const string LastSyncKey = "cloud_sync.last_sync_timestamp";
    private const string ListEtagKey = "cloud_sync.list_etag";
    private const string SyncEnabledKey = "sync_conversations";
    private const string BoundAccountKey = "cloud_sync.bound_account";
    private const string DetailRefreshPrefix = "cloud_sync.detail_refresh.";
    private const string DetailParserVersionPrefix = "cloud_sync.detail_parser_version.";
    private const string DetailParserVersion = "2026-12-25.unclosed-bare-dsanalysis-v5";
    private const string ConversationSyncPrefix = "cloud_sync.conversation_timestamp.";
    private const string ConversationMetadataPrefix = "cloud_sync.metadata.";
    private const string ConversationContentRevPrefix = "cloud_sync.content_rev.";
    private const string TitleGeneratedPrefix = "cloud_sync.ai_title_generated.";
    /// <summary>
    /// Work-mode (MolaGPT local-tools agent) cloud sync is intentionally NOT
    /// surfaced yet. Work conversations stay local for now; the sync pipeline
    /// only processes <see cref="MolaGptProviderIds.Proxy"/> (Chat) rows. This flag is
    /// the seam for a future opt-in: when flipped, extend
    /// <see cref="IsMolaGptCloudConversation"/> to also admit Work rows and add
    /// a Work-specific upload branch. No UI references this — it is code-level
    /// pre-wiring only.
    /// </summary>
    private const bool WorkCloudSyncEnabled = false;
    private const string EpochIso = "1970-01-01T00:00:00.000Z";
    private const int ChunkSize = 5 * 1024 * 1024;
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PushTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan TitleTimeout = TimeSpan.FromSeconds(15);
    // Single-conversation detail fetch (opening a conversation). The shared
    // HttpClient has Timeout.InfiniteTimeSpan, so without this an unreachable
    // network leaves the request — and the "正在修复对话显示..." status —
    // hung forever. Bounded so a bad network fails fast and resets state.
    private static readonly TimeSpan DetailFetchTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PeriodicSyncInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan ForegroundCatchUpInterval = TimeSpan.FromSeconds(15);

    // .NET 8 marks JsonSerializerOptions read-only on first use through
    // JsonContent.Create. If TypeInfoResolver hasn't been set explicitly
    // by then, every subsequent JsonContent.Create call throws
    // "JsonSerializerOptions instance must specify a TypeInfoResolver
    // setting before being marked as read-only". The reflection-based
    // resolver is fine for our use (no AOT requirements here).
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private readonly HttpClient _http;
    private readonly MolaGptAuthService _auth;
    private readonly ConversationRepository _conversations;
    private readonly MessageRepository _messages;
    private readonly SettingsRepository _settings;
    private readonly IActivityTracker _activity;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private CancellationTokenSource? _periodicSyncCts;
    private volatile bool _background;
    private volatile bool _inactive;

    public void SetWindowInactive(bool inactive) => _inactive = inactive;
    private long _lastSyncAttemptTicks = DateTime.UtcNow.Ticks;

    public event EventHandler<CloudSyncStatusChangedEventArgs>? StatusChanged;
    public event EventHandler? LocalConversationsChanged;
    public event EventHandler? ListSynchronized;
    /// <summary>Returns true while a soft-deleted conversation is still inside the local undo window.</summary>
    public Func<string, bool>? IsDeletionPendingUndo { get; set; }
    public bool IsSyncing => _syncGate.CurrentCount == 0;
    public bool IsCloudSyncEnabled =>
        _auth.ReadSession().IsLoggedIn
        && !(bool.TryParse(_settings.Get(SyncEnabledKey), out var enabled) && !enabled);

    public bool NeedsDetailRefresh(string conversationId)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        if (string.IsNullOrWhiteSpace(_settings.Get(DetailRefreshKey(conversationId)))) return false;
        var version = _conversations.GetCloudVersion(conversationId, ConversationSyncPrefix);
        return version is not null
            && version.Row.DeletedAt is null
            && IsCloudSyncable(version.Row)
            && !version.Changes.HasFlag(CloudChanges.Messages);
    }

    public bool RequiresCloudDeletion(ConversationRow row) => IsCloudSyncable(row);

    public async Task<IReadOnlySet<string>> ConfirmDeletionsForPurgeAsync(
        IReadOnlyList<ConversationRow> rows, CancellationToken ct = default)
    {
        var session = _auth.ReadSession();
        var jwt = _auth.CurrentJwt;
        if (rows.Count == 0 || string.IsNullOrWhiteSpace(jwt) || !session.IsLoggedIn
            || !string.Equals(_settings.Get(BoundAccountKey), session.Username, StringComparison.Ordinal)
            || (bool.TryParse(_settings.Get(SyncEnabledKey), out var enabled) && !enabled)
            || !_syncGate.Wait(0))
            return new HashSet<string>();
        using var activityLease = _activity.Acquire("cloud-purge");
        try
        {
            ThrowIfAccountChanged(session.Generation, session.Username);
            var candidates = rows.Select(row => (Version: _conversations.GetCloudVersion(row.Id, ConversationSyncPrefix), row.DeletedAt))
                .Where(item => item.Version is not null && item.Version.Row.DeletedAt == item.DeletedAt)
                .Select(item => item.Version!).DistinctBy(version => version.Row.Id).ToArray();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(PushTimeout);
            return await SyncDeletionsAsync(jwt, candidates, session.Generation, timeout.Token).ConfigureAwait(false);
        }
        finally { _syncGate.Release(); }
    }

    public void ForgetPurgedConversation(string id)
    {
        foreach (var key in DeletedConversationChanges(id).Keys)
            _settings.Remove(key);
    }

    public CloudSyncService(
        HttpClient http,
        MolaGptAuthService auth,
        ConversationRepository conversations,
        MessageRepository messages,
        SettingsRepository settings,
        IActivityTracker? activity = null)
    {
        _http = http;
        _auth = auth;
        _conversations = conversations;
        _messages = messages;
        _settings = settings;
        _activity = activity ?? NullActivityTracker.Instance;
    }

    private bool IsCurrentAccount(long generation, string? username) =>
        _auth.SessionGeneration == generation
        && !string.IsNullOrWhiteSpace(_auth.CurrentJwt)
        && string.Equals(_auth.CurrentUsername, username, StringComparison.Ordinal);

    private void ThrowIfAccountChanged(long generation, string? username)
    {
        if (!IsCurrentAccount(generation, username))
            throw new OperationCanceledException("账户切换，请求已取消。");
    }

    // Keep the thousands-of-rows merge loop free of credential decryptions.
    private void ThrowIfAccountGenerationChanged(long generation)
    {
        if (_auth.SessionGeneration != generation)
            throw new OperationCanceledException("账户切换，请求已取消。");
    }

    // Preserve already-signed-in legacy users at startup, before any cloud sync.
    // A subsequent interactive login must never adopt orphaned unknown history.
    public void AdoptSignedInAccountAtStartup()
    {
        var username = _auth.CurrentUsername;
        if (string.IsNullOrWhiteSpace(_auth.CurrentJwt)
            || string.IsNullOrWhiteSpace(username)
            || !string.IsNullOrWhiteSpace(_settings.Get(BoundAccountKey))) return;

        _settings.Set(BoundAccountKey, username);
    }

    public void BindCurrentAccountAfterLogin() => EnforceAccountBinding();

    public async Task<CloudSyncResult> SyncAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        bool publishStatus = true,
        bool userInitiated = true)
    {
        if (!_syncGate.Wait(0))
            throw new InvalidOperationException("云同步正在进行中。");

        using var activityLease = _activity.Acquire("cloud-sync");
        Interlocked.Exchange(ref _lastSyncAttemptTicks, DateTime.UtcNow.Ticks);
        var sessionGeneration = _auth.SessionGeneration;
        var sessionAccount = _auth.CurrentUsername;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SyncTimeout);
        var token = timeoutCts.Token;
        void Report(string message)
        {
            if (_auth.SessionGeneration != sessionGeneration) return;
            progress?.Report(message);
            if (publishStatus)
                PublishStatus(sessionGeneration, CloudSyncState.Syncing, message, userInitiated);
        }

        try
        {
            if (publishStatus)
                PublishStatus(sessionGeneration, CloudSyncState.Syncing, "正在同步对话...", userInitiated);
            var jwt = _auth.CurrentJwt;
            if (string.IsNullOrWhiteSpace(jwt))
                throw new InvalidOperationException("请先登录 MolaGPT 账号。");

            if (bool.TryParse(_settings.Get(SyncEnabledKey), out var enabled) && !enabled)
                throw new InvalidOperationException("请先开启对话数据同步。");
            ThrowIfAccountChanged(sessionGeneration, sessionAccount);

            // Account-binding guard (cross-account leak prevention): if the
            // local MolaGPT data is bound to a different account than the one
            // now logged in, purge the previous account's local conversations
            // and reset sync state BEFORE building the dirty set. Otherwise a
            // first sync would upload the previous account's retained
            // conversations to the new account.
            var accountBinding = await Task.Run(() => EnforceAccountBindingForSession(sessionGeneration), token)
                .ConfigureAwait(false);
            ThrowIfAccountChanged(sessionGeneration, sessionAccount);

            var lastSync = _settings.Get(LastSyncKey) ?? EpochIso;
            var versions = await Task.Run(() => _conversations.ListCloudVersions(ConversationSyncPrefix)
                .Where(version => IsCloudSyncable(version.Row))
                .ToDictionary(version => version.Row.Id, StringComparer.Ordinal), token).ConfigureAwait(false);

            Report("正在同步删除状态...");
            ThrowIfAccountChanged(sessionGeneration, sessionAccount);
            var hasPendingUndoDeletes = versions.Values.Any(version => version.Row.DeletedAt is not null
                && version.Changes != CloudChanges.None
                && IsDeletionPendingUndo?.Invoke(version.Row.Id) == true);
            var deletedIds = await SyncDeletionsAsync(jwt,
                versions.Values.Where(version => version.Changes != CloudChanges.None).ToArray(),
                sessionGeneration, token).ConfigureAwait(false);
            ThrowIfAccountChanged(sessionGeneration, sessionAccount);

            Report("正在整理本地对话...");
            var uploads = await Task.Run(() => BuildConversationUploads(versions.Values), token).ConfigureAwait(false);
            var dirty = new JsonArray(uploads.Where(upload => !upload.AlreadySubmitted)
                .Select(upload => upload.ToPayload()).ToArray());
            ThrowIfAccountChanged(sessionGeneration, sessionAccount);
            Report(dirty.Count > 0
                ? $"正在上传 {dirty.Count} 个本地更新..."
                : "正在拉取云端对话列表...");

            var cachedListEtag = uploads.Count == 0 && deletedIds.Count == 0 && !hasPendingUndoDeletes
                ? _settings.Get(ListEtagKey) : null;
            var (syncResult, syncTimestamp) = await PostFullSyncAsync(jwt, lastSync, dirty, token, progress, cachedListEtag)
                .ConfigureAwait(false);
            ThrowIfAccountChanged(sessionGeneration, sessionAccount);
            var batchSyncResults = syncResult["sync_results"] as JsonObject;

            if (!string.IsNullOrEmpty(cachedListEtag) && syncResult["unchanged"]?.GetValue<bool>() == true)
            {
                var returnedEtag = syncResult["list_etag"]?.GetValue<string>();
                if (!_auth.TryCommitForSession(sessionGeneration, () =>
                    {
                        token.ThrowIfCancellationRequested();
                        _settings.Set(LastSyncKey, syncTimestamp);
                        if (!string.IsNullOrWhiteSpace(returnedEtag))
                            _settings.Set(ListEtagKey, returnedEtag);
                        return true;
                    }))
                    ThrowIfAccountGenerationChanged(sessionGeneration);
                Interlocked.Exchange(ref _lastSyncAttemptTicks, DateTime.UtcNow.Ticks);
                if (accountBinding.PurgedConversationCount > 0)
                    LocalConversationsChanged?.Invoke(this, EventArgs.Empty);
                ListSynchronized?.Invoke(this, EventArgs.Empty);
                if (publishStatus)
                    PublishStatus(sessionGeneration, CloudSyncState.Success, "同步成功", userInitiated);
                return new CloudSyncResult(
                    Uploaded: 0,
                    Downloaded: 0,
                    Deleted: accountBinding.PurgedConversationCount,
                    LastSyncTimestamp: syncTimestamp,
                    ChangedRows: [],
                    RemovedIds: accountBinding.PurgedIds.ToList(),
                    RequiresFullReload: false);
            }

            if (dirty.Count > 0 && !HasServerMetadata(syncResult))
            {
                Report("正在刷新云端对话列表...");
                (syncResult, syncTimestamp) = await PostFullSyncAsync(jwt, syncTimestamp, new JsonArray(), token, progress)
                    .ConfigureAwait(false);
                ThrowIfAccountChanged(sessionGeneration, sessionAccount);
            }

            if (syncResult["full_metadata_list"] is not JsonArray serverList)
                throw new InvalidDataException("云端会话列表格式错误。");
            Report("正在合并对话列表...");
            var (uploadedRows, superseded, unconfirmed) = await Task.Run(
                () => ConfirmUploadsAsync(jwt, uploads, serverList, batchSyncResults, syncTimestamp, sessionGeneration, token), token)
                .ConfigureAwait(false);
            var serverListEtag = syncResult["list_etag"]?.GetValue<string>();
            var merge = await Task.Run(() =>
            {
                ThrowIfAccountChanged(sessionGeneration, sessionAccount);
                var result = MergeServerMetadata(syncResult, serverList, syncTimestamp, sessionGeneration, sessionAccount,
                    versions, superseded, token);
                if (!_auth.TryCommitForSession(sessionGeneration, () =>
                    {
                        token.ThrowIfCancellationRequested();
                        _settings.Set(LastSyncKey, syncTimestamp);
                        if (unconfirmed == 0 && !hasPendingUndoDeletes && result.FullyMerged
                            && !string.IsNullOrWhiteSpace(serverListEtag))
                            _settings.Set(ListEtagKey, serverListEtag);
                        else
                            _settings.Remove(ListEtagKey);
                        return true;
                    }))
                    ThrowIfAccountGenerationChanged(sessionGeneration);
                return result;
            }, token).ConfigureAwait(false);
            ThrowIfAccountChanged(sessionGeneration, sessionAccount);
            Interlocked.Exchange(ref _lastSyncAttemptTicks, DateTime.UtcNow.Ticks);
            var hasLocalDiff = accountBinding.PurgedConversationCount > 0
                || deletedIds.Count > 0
                || uploadedRows.Count > 0
                || merge.ChangedRows.Count > 0
                || merge.RemovedIds.Count > 0;
            if (hasLocalDiff)
                LocalConversationsChanged?.Invoke(this, EventArgs.Empty);
            ListSynchronized?.Invoke(this, EventArgs.Empty);
            if (unconfirmed > 0)
                throw new InvalidOperationException($"云端未确认 {unconfirmed} 个本地更新，改动已保留。");

            if (publishStatus)
                PublishStatus(sessionGeneration, CloudSyncState.Success, "同步成功", userInitiated);
            return new CloudSyncResult(
                Uploaded: uploadedRows.Count,
                Downloaded: merge.Upserted,
                Deleted: accountBinding.PurgedConversationCount + deletedIds.Count + merge.RemoteDeleted,
                LastSyncTimestamp: syncTimestamp,
                ChangedRows: merge.ChangedRows.Concat(uploadedRows).ToList(),
                RemovedIds: accountBinding.PurgedIds
                    .Concat(deletedIds)
                    .Concat(merge.RemovedIds)
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                RequiresFullReload: false);
        }
        catch (OperationCanceledException) when (!IsCurrentAccount(sessionGeneration, sessionAccount))
        {
            DiagnosticLog.Write("sync", "discarded stale result after account change");
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            DiagnosticLog.Write("sync", "sync timed out");
            if (publishStatus)
                PublishStatus(sessionGeneration, CloudSyncState.Error, "云同步超时", userInitiated);
            throw new TimeoutException("云同步超时，请稍后重试。");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Write("sync", $"sync failed type={ex.GetType().Name}");
            if (publishStatus)
                PublishStatus(sessionGeneration, CloudSyncState.Error, $"同步失败：{ex.Message}", userInitiated);
            throw;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public void StartPeriodicSync()
    {
        if (_periodicSyncCts is not null) return;
        _periodicSyncCts = new CancellationTokenSource();
        _ = RunPeriodicSyncAsync(_periodicSyncCts.Token);
    }

    public void StopPeriodicSync()
    {
        var cts = _periodicSyncCts;
        _periodicSyncCts = null;
        if (cts is null) return;
        cts.Cancel();
        cts.Dispose();
    }

    /// <summary>
    /// 窗口最小化 / 隐藏到托盘期间不做周期同步。一次同步会在 LOH 上分配几十 MB，
    /// 而 LOH 默认不压缩，于是每三分钟就把刚回收掉的堆重新填回去；后台又没有用户
    /// 在产生新对话，这笔开销买不到东西。
    ///
    /// 回到前台时，若距上次同步已超过一个周期，立刻补一次，不等下一次 tick。
    /// 计时器本身继续走——它一次 tick 不分配什么，停掉再重启只会多出生命周期竞争。
    /// </summary>
    public void SetBackgroundMode(bool background)
    {
        if (_background == background) return;
        _background = background;
        if (background) return;

        var ct = _periodicSyncCts?.Token ?? CancellationToken.None;
        _ = TrySyncIfStaleAsync(ForegroundCatchUpInterval, ct);
    }

    public Task<CloudSyncResult?> TrySyncIfStaleAsync(
        TimeSpan minInterval,
        CancellationToken ct = default,
        bool publishStatus = true,
        bool userInitiated = false)
    {
        var elapsed = DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastSyncAttemptTicks);
        if (elapsed < minInterval.Ticks) return Task.FromResult<CloudSyncResult?>(null);
        return TryPeriodicSyncAsync(ct, publishStatus, userInitiated);
    }

    /// <param name="userInitiated">
    /// False for syncs the app starts on its own (the one at launch, for
    /// example). Those still update the header chip, but they do not narrate
    /// themselves with a banner — the user did not ask, so there is nothing to
    /// report unless it fails.
    /// </param>
    public async Task<CloudSyncResult?> RequestForegroundSyncAsync(
        CancellationToken ct = default,
        bool userInitiated = true)
    {
        if (IsSyncing) return null;
        return await TryPeriodicSyncAsync(ct, publishStatus: true, userInitiated).ConfigureAwait(false);
    }

    private async Task RunPeriodicSyncAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(PeriodicSyncInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_background) continue;
                if (_inactive)
                {
                    await TrySyncIfStaleAsync(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
                    continue;
                }
                await TryPeriodicSyncAsync(ct, publishStatus: true, userInitiated: false).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<CloudSyncResult?> TryPeriodicSyncAsync(
        CancellationToken ct,
        bool publishStatus,
        bool userInitiated)
    {
        if (string.IsNullOrWhiteSpace(_auth.CurrentJwt)) return null;
        if (bool.TryParse(_settings.Get(SyncEnabledKey), out var enabled) && !enabled)
        {
            return null;
        }
        if (IsSyncing) return null;

        try
        {
            return await SyncAsync(null, ct, publishStatus, userInitiated).ConfigureAwait(false);
        }
        catch
        {
            // The status event already carries foreground failures; periodic failures
            // should not interrupt the user flow.
            return null;
        }
    }

    public async Task UpdateCloudSyncSettingAsync(bool enabled, CancellationToken ct = default)
    {
        var generation = _auth.SessionGeneration;
        var jwt = _auth.CurrentJwt;
        if (string.IsNullOrWhiteSpace(jwt) || generation != _auth.SessionGeneration) return;

        await PostSyncAsync(jwt, new JsonObject
        {
            ["action"] = "update_setting",
            ["setting"] = "cloud_sync_enabled",
            ["value"] = enabled
        }, ct).ConfigureAwait(false);

        PublishStatus(generation, enabled ? CloudSyncState.Idle : CloudSyncState.Disabled,
            enabled ? "云同步已开启" : "云同步已关闭");
    }

    /// <summary>
    /// Syncs the personalized-memory master toggle to the server
    /// (<c>sync.php update_setting personalized_memory_enabled</c>). Unlike
    /// <see cref="UpdateCloudSyncSettingAsync"/> this publishes nothing: the
    /// caller owns the Tracks row's inline status.
    /// </summary>
    public async Task UpdateTracksSettingAsync(bool enabled, CancellationToken ct = default)
    {
        var generation = _auth.SessionGeneration;
        var jwt = _auth.CurrentJwt;
        if (string.IsNullOrWhiteSpace(jwt) || generation != _auth.SessionGeneration) return;

        await PostSyncAsync(jwt, new JsonObject
        {
            ["action"] = "update_setting",
            ["setting"] = "personalized_memory_enabled",
            ["value"] = enabled
        }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, string>> SearchConversationsAsync(string keyword, CancellationToken ct = default)
    {
        var jwt = _auth.CurrentJwt;
        if (string.IsNullOrWhiteSpace(jwt)) return new Dictionary<string, string>();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(DetailFetchTimeout);
        JsonObject result;
        try
        {
            result = await PostSyncAsync(jwt, new JsonObject
            {
                ["action"] = "search_conversations",
                ["keyword"] = keyword,
                ["title_only"] = false
            }, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("云端搜索超时，请稍后重试。", ex);
        }

        ct.ThrowIfCancellationRequested();
        if (!string.Equals(jwt, _auth.CurrentJwt, StringComparison.Ordinal))
            return new Dictionary<string, string>();

        var results = result["results"] as JsonArray
            ?? throw new InvalidOperationException("云端搜索返回格式错误。");
        var matches = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var hit in results.OfType<JsonObject>())
        {
            var id = hit["conversation"]?["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id)) continue;
            var snippet = (hit["matched_messages"] as JsonArray)?.OfType<JsonObject>()
                .Select(message => message["content"]?.GetValue<string>())
                .FirstOrDefault(content => content?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true)
                ?? string.Empty;
            matches[id] = snippet.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        }
        return matches;
    }

    public async Task<bool> FetchConversationToLocalAsync(string conversationId, CancellationToken ct = default)
    {
        var jwt = _auth.CurrentJwt;
        var generation = _auth.SessionGeneration;
        var username = _auth.CurrentUsername;
        if (string.IsNullOrWhiteSpace(jwt) || !IsCurrentAccount(generation, username)) return false;

        var eligible = await Task.Run(() =>
        {
            return _auth.TryCommitForSession(generation, () => EnforceAccountBinding().PurgedConversationCount == 0);
        }, ct).ConfigureAwait(false);
        if (!eligible) return false;

        var version = _conversations.GetCloudVersion(conversationId, ConversationSyncPrefix);
        if (version is null || version.Row.DeletedAt is not null || !IsCloudSyncable(version.Row)
            || version.Changes.HasFlag(CloudChanges.Messages))
            return false;
        var existing = version.Row;

        var refreshKey = DetailRefreshKey(conversationId);
        var needsRefresh = !string.IsNullOrWhiteSpace(_settings.Get(refreshKey));
        var isSyncedConversation = !string.IsNullOrWhiteSpace(version.SyncTimestamp);
        var needsParserRefresh = isSyncedConversation
                                 && _settings.Get(DetailParserVersionKey(conversationId)) != DetailParserVersion;
        var hasMessages = _messages.HasActiveMessages(conversationId);
        if (hasMessages && !needsRefresh && !needsParserRefresh) return false;

        using var detailCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        detailCts.CancelAfter(DetailFetchTimeout);
        try
        {
            var detail = await FetchConversationAsync(jwt, conversationId, detailCts.Token).ConfigureAwait(false);
            detailCts.Token.ThrowIfCancellationRequested();
            if (detail is null || detail["messages"] is not JsonArray { Count: > 0 } messages) return false;

            var changes = new Dictionary<string, string?>
            {
                [refreshKey] = null,
                [DetailParserVersionKey(conversationId)] = DetailParserVersion
            };
            var fetchedRev = detail["content_rev"]?.GetValue<string>()
                ?? (detail["metadata"] as JsonObject)?["content_rev"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(fetchedRev))
                changes[ContentRevKey(conversationId)] = fetchedRev;
            ConversationRow? row = null;
            if (detail["metadata"] is JsonObject metadata)
            {
                if (metadata["id"]?.GetValue<string>() is { } remoteId && remoteId != conversationId)
                    throw new InvalidDataException("云端详情的会话标识不匹配。");
                var updated = ParseCloudTimestamp(metadata["updated_at"] ?? metadata["time"]);
                if (hasMessages && updated > 0 && updated < existing.UpdatedAt && string.IsNullOrWhiteSpace(fetchedRev)) return false;
                if (version.Changes == CloudChanges.None)
                    row = ToLocalConversation(conversationId, metadata, existing);
                KeepNewerThinking(metadata, GetThinking(conversationId));
                changes[CloudMetadataKey(conversationId)] = metadata.ToJsonString(JsonOptions);
                changes[ConversationSyncKey(conversationId)] = metadata["updated_at"]?.GetValue<string>()
                    ?? metadata["time"]?.GetValue<string>() ?? DateTimeOffset.UtcNow.ToString("O");
            }

            var incoming = ToLocalMessages(conversationId, messages).ToArray();
            if (!ApplyCloudSnapshot(generation, conversationId, version.Revision, row, incoming, changes, detailCts.Token, version.Changes))
                return false;
            if (!ct.IsCancellationRequested && IsCurrentAccount(generation, username))
                PublishStatus(generation, CloudSyncState.Success, "对话已更新");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || !IsCurrentAccount(generation, username))
        {
            // Caller cancelled (e.g. switched to another conversation). Stay
            // quiet; the new load drives its own status.
            return false;
        }
        catch (OperationCanceledException)
        {
            // Our own DetailFetchTimeout fired — the network is unreachable or
            // too slow. Surface a recoverable error instead of hanging on the
            // "正在修复对话显示..." spinner forever.
            DiagnosticLog.Write("sync", "conversation detail fetch timed out");
            PublishStatus(generation, CloudSyncState.Error, "网络不稳定，对话加载超时，请稍后重试。");
            return false;
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || !IsCurrentAccount(generation, username)) return false;
            DiagnosticLog.Write("sync", $"conversation detail fetch failed type={ex.GetType().Name}");
            PublishStatus(generation, CloudSyncState.Error, $"拉取对话失败：{ex.Message}");
            return false;
        }

    }

    private bool ApplyCloudSnapshot(long generation, string id, string? revision, ConversationRow? row,
        IEnumerable<MessageRow>? messages, IReadOnlyDictionary<string, string?> settings, CancellationToken ct,
        CloudChanges? changes = null) =>
        _auth.TryCommitForSession(generation, () => _conversations.TryApplyCloudSnapshot(id, revision, row, messages, settings, ct, changes));

    /// <summary>
    /// Import a remote run without replacing locally stored history.
    /// </summary>
    public async Task<bool> RefreshConversationRunAsync(string conversationId, string runId, bool terminalOnly, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return false;
        var jwt = _auth.CurrentJwt;
        var generation = _auth.SessionGeneration;
        var username = _auth.CurrentUsername;
        if (string.IsNullOrWhiteSpace(jwt) || !IsCurrentAccount(generation, username) || !IsCloudSyncEnabled)
            return false;

        using var detailCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        detailCts.CancelAfter(DetailFetchTimeout);
        try
        {
            var existing = _conversations.GetCloudVersion(conversationId, ConversationSyncPrefix);
            if (existing?.Row.DeletedAt is not null) return false;
            var detail = await FetchConversationAsync(jwt, conversationId, detailCts.Token).ConfigureAwait(false);
            if (detail is null || detail["messages"] is not JsonArray { Count: > 0 } messages) return false;
            var remoteRun = FindCloudRun(messages, runId);
            if (remoteRun is null || (terminalOnly && !IsTerminalRun(GetCloudRunStatus(remoteRun)))) return false;
            var fetchedRev = detail["content_rev"]?.GetValue<string>()
                ?? (detail["metadata"] as JsonObject)?["content_rev"]?.GetValue<string>();

            if (_messages.FindByStreamRunId(conversationId, runId) is { } localMessage)
            {
                // An active run already has a usable local placeholder.
                if (!IsTerminalRun(GetCloudRunStatus(remoteRun))) return true;
                return ApplyRemoteRun(generation, existing, localMessage, remoteRun, messages, fetchedRev, detailCts.Token);
            }
            if (_messages.ListAll(conversationId).Count != 0
                && existing is not null && existing.Changes.HasFlag(CloudChanges.Messages))
                return false;

            var metadata = detail["metadata"] as JsonObject ?? new JsonObject { ["id"] = conversationId };
            KeepNewerThinking(metadata, GetThinking(conversationId));
            var row = ToLocalConversation(conversationId, metadata, existing?.Row);
            var changes = new Dictionary<string, string?>
            {
                [DetailRefreshKey(conversationId)] = null,
                [DetailParserVersionKey(conversationId)] = DetailParserVersion,
                [CloudMetadataKey(conversationId)] = metadata.ToJsonString(JsonOptions),
                [ConversationSyncKey(conversationId)] = metadata["updated_at"]?.GetValue<string>()
                    ?? metadata["time"]?.GetValue<string>() ?? DateTimeOffset.UtcNow.ToString("O")
            };
            if (!string.IsNullOrWhiteSpace(fetchedRev))
                changes[ContentRevKey(conversationId)] = fetchedRev;
            var incoming = ToLocalMessages(conversationId, messages).ToArray();
            var applied = ApplyCloudSnapshot(generation, conversationId, existing?.Revision, row, incoming, changes,
                detailCts.Token, existing?.Changes ?? CloudChanges.None);
            if (applied) LocalConversationsChanged?.Invoke(this, EventArgs.Empty);
            return applied;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private bool ApplyRemoteRun(long generation, CloudConversationVersion? version, MessageRow localMessage,
        JsonObject remoteRun, JsonArray remoteMessages, string? remoteRevision, CancellationToken ct)
    {
        if (version is null) return false;
        var imported = ToLocalMessages(localMessage.ConversationId, new JsonArray(remoteRun.DeepClone())).Single();
        var updated = localMessage with { Content = imported.Content, Meta = imported.Meta };
        var changes = version.Changes;
        var settings = new Dictionary<string, string?>();
        if (!string.IsNullOrEmpty(remoteRevision) && JsonNode.DeepEquals(remoteMessages,
                ToCloudMessages(_messages.List(localMessage.ConversationId).Select(message => message.Id == updated.Id
                    ? updated : message).ToArray())))
        {
            // Confirm the body only if every active message matches the cloud.
            changes &= ~(CloudChanges.Messages | CloudChanges.AwaitingConfirmation);
            settings[ContentRevKey(localMessage.ConversationId)] = remoteRevision;
            settings[DetailRefreshKey(localMessage.ConversationId)] = null;
        }
        var applied = _auth.TryCommitForSession(generation, () => _conversations.TryApplyCloudSnapshot(
            localMessage.ConversationId, version.Revision, null, null, settings, ct, changes, updated));
        if (applied) LocalConversationsChanged?.Invoke(this, EventArgs.Empty);
        return applied;
    }

    /// <summary>Async non-blocking placeholder sync right after local persistence; retries transiently.</summary>
    public async Task PushPlaceholderAsync(string conversationId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId) || !IsCloudSyncEnabled) return;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (ct.IsCancellationRequested || !IsCloudSyncEnabled) return;
            try
            {
                var outcome = await PushConversationWithResultAsync(conversationId, targetRunId: null, ct).ConfigureAwait(false);
                if (outcome.Succeeded || outcome.Status is "deleted" or "skipped") return;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Transient failure: retry with short backoff; model stream is never blocked.
            }
            try { await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task<string?> CompleteConversationTurnAsync(string conversationId, CancellationToken ct = default)
    {
        var (title, _) = await CompleteConversationTurnWithOutcomeAsync(conversationId, targetRunId: null, ct).ConfigureAwait(false);
        return title;
    }

    public async Task<(string? GeneratedTitle, CloudPushOutcome Push)> CompleteConversationTurnWithOutcomeAsync(
        string conversationId,
        string? targetRunId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId))
            return (null, new CloudPushOutcome(false, "skipped", null));

        var session = _auth.ReadSession();
        if (!session.IsLoggedIn || !await Task.Run(() => _auth.TryCommitForSession(session.Generation,
                () => EnforceAccountBinding().PurgedConversationCount == 0), ct).ConfigureAwait(false))
            return (null, new CloudPushOutcome(false, "skipped", null));

        var row = await Task.Run(() => _conversations.Get(conversationId), ct)
            .ConfigureAwait(false);
        if (row is null || !IsCloudSyncable(row))
            return (null, new CloudPushOutcome(false, "skipped", null));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(PushTimeout);
        var token = timeoutCts.Token;

        string? generatedTitle = null;
        using var titleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        titleCts.CancelAfter(TitleTimeout);
        if (session.Generation != _auth.SessionGeneration)
            return (null, new CloudPushOutcome(false, "skipped", null));
        try
        {
            generatedTitle = await TryGenerateAiTitleAsync(conversationId, titleCts.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            generatedTitle = null;
        }

        if (!IsCloudSyncEnabled)
            return (generatedTitle, new CloudPushOutcome(true, "sync_disabled", null));

        try
        {
            var outcome = await PushConversationWithResultAsync(conversationId, targetRunId, token).ConfigureAwait(false);
            return (generatedTitle, outcome);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return (generatedTitle, new CloudPushOutcome(false, "failed", null));
        }
    }

    public async Task<bool> PushSingleConversationAsync(string conversationId, CancellationToken ct = default)
    {
        var outcome = await PushConversationWithResultAsync(conversationId, targetRunId: null, ct).ConfigureAwait(false);
        return outcome.Succeeded;
    }

    public async Task<CloudPushOutcome> PushConversationWithResultAsync(
        string conversationId,
        string? targetRunId = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(conversationId)) return new(false, "skipped", null);
        var generation = _auth.SessionGeneration;
        var username = _auth.CurrentUsername;
        await _syncGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var jwt = _auth.CurrentJwt;
            if (string.IsNullOrWhiteSpace(jwt) || !IsCurrentAccount(generation, username))
                return new(false, "skipped", null);
            if (bool.TryParse(_settings.Get(SyncEnabledKey), out var enabled) && !enabled)
                return new(false, "skipped", null);

            var accountBinding = await Task.Run(() => EnforceAccountBindingForSession(generation), ct).ConfigureAwait(false);
            if (!IsCurrentAccount(generation, username) || accountBinding.PurgedConversationCount > 0)
                return new(false, "skipped", null);

            ConversationUpload? rebasedUpload = null;
            var preserveLocalChanges = false;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var upload = rebasedUpload ?? await Task.Run(() =>
                {
                    var version = _conversations.GetCloudVersion(conversationId, ConversationSyncPrefix);
                    return version is not null && IsCloudSyncable(version.Row)
                        ? BuildConversationUpload(version, includeMessages: true) : null;
                }, ct).ConfigureAwait(false);

                if (upload?.Messages.Count is not > 0 || !IsCurrentAccount(generation, username))
                {
                    if (targetRunId is not null && IsCurrentAccount(generation, username))
                    {
                        var detail = await FetchConversationAsync(jwt, conversationId, ct).ConfigureAwait(false);
                        if (!IsCurrentAccount(generation, username)
                            || detail?["messages"] is not JsonArray remoteMessages
                            || FindCloudRun(remoteMessages, targetRunId) is not { } remoteRun
                            || !IsTerminalRun(GetCloudRunStatus(remoteRun)))
                            return new(false, "unconfirmed", null);
                    }
                    var existingRev = _settings.Get(ContentRevKey(conversationId));
                    return new(true, "in_sync", existingRev);
                }
                if (_conversations.GetCloudRevision(conversationId) != upload.Version.Revision)
                    break;

                PublishStatus(generation, CloudSyncState.Syncing, "正在同步当前对话...");
                var (result, cursor) = await PostFullSyncAsync(jwt, _settings.Get(LastSyncKey) ?? EpochIso,
                    new JsonArray(upload.ToPayload()), ct).ConfigureAwait(false);
                if (!IsCurrentAccount(generation, username)) return new(false, "skipped", null);

                var syncResults = result["sync_results"] as JsonObject;
                var itemResult = syncResults?[conversationId] as JsonObject;
                var itemStatus = itemResult?["status"]?.GetValue<string>();
                var itemRev = itemResult?["content_rev"]?.GetValue<string>();

                if (itemStatus == "deleted")
                {
                    var deletedSettings = DeletedConversationChanges(conversationId);
                    deletedSettings[ListEtagKey] = null;
                    ApplyCloudSnapshot(generation, conversationId, upload.Version.Revision,
                        upload.Version.Row with { DeletedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                        null, deletedSettings, ct, CloudChanges.None);
                    LocalConversationsChanged?.Invoke(this, EventArgs.Empty);
                    PublishStatus(generation, CloudSyncState.Idle, string.Empty);
                    return new(false, "deleted", null);
                }

                if (itemStatus == "conflict")
                {
                    var latest = await FetchConversationAsync(jwt, conversationId, ct).ConfigureAwait(false);
                    if (latest is null)
                    {
                        PublishStatus(generation, CloudSyncState.Error, "无法获取云端对话，改动已保留");
                        return new(false, "unconfirmed", null);
                    }
                    var latestMessages = latest["messages"] as JsonArray ?? new JsonArray();
                    var latestMeta = latest["metadata"] as JsonObject ?? new JsonObject { ["id"] = conversationId };
                    var latestRev = latest["content_rev"]?.GetValue<string>()
                        ?? latestMeta["content_rev"]?.GetValue<string>()
                        ?? itemRev;
                    if (targetRunId is null) break;
                    var remoteRun = FindCloudRun(latestMessages, targetRunId);
                    if (remoteRun is not null && IsTerminalRun(GetCloudRunStatus(remoteRun)))
                    {
                        if (_messages.FindByStreamRunId(conversationId, targetRunId) is { } localMessage)
                            ApplyRemoteRun(generation, upload.Version, localMessage, remoteRun, latestMessages, latestRev, ct);
                        PublishStatus(generation, CloudSyncState.Idle, string.Empty);
                        return new(true, "merged_from_server", latestRev);
                    }
                    var (mergedCloudMessages, needsReupload) = MergeCloudConflictMessages(latestMessages, upload.Messages, targetRunId);
                    if (!needsReupload || string.IsNullOrEmpty(latestRev)) break;
                    preserveLocalChanges |= !JsonNode.DeepEquals(mergedCloudMessages, upload.Messages);
                    KeepNewerThinking(latestMeta, upload.Metadata["thinking"] as JsonObject);
                    rebasedUpload = upload with { Metadata = latestMeta, Messages = mergedCloudMessages, BaseContentRev = latestRev };
                    continue;
                }

                if (itemStatus is "ok" or "unchanged_same_body")
                {
                    var metaToSave = upload.Metadata.DeepClone() as JsonObject ?? new JsonObject();
                    if (!string.IsNullOrWhiteSpace(itemRev)) metaToSave["content_rev"] = itemRev;
                    var settingsChanges = CloudMetadataChanges(conversationId, metaToSave, cursor, itemRev);
                    if (itemStatus == "ok") settingsChanges[ListEtagKey] = null;
                    if (!preserveLocalChanges)
                        ApplyCloudSnapshot(generation, conversationId, upload.Version.Revision, upload.UpdatedRow, null,
                            settingsChanges, ct, CloudChanges.None);
                    else if (itemStatus == "ok")
                        _settings.Remove(ListEtagKey);
                    PublishStatus(generation, CloudSyncState.Idle, string.Empty);
                    if (targetRunId is not null && (FindCloudRun(upload.Messages, targetRunId) is not { } sentRun
                        || !IsTerminalRun(GetCloudRunStatus(sentRun))))
                        return new(false, "unconfirmed", itemRev);
                    return new(true, itemStatus, itemRev);
                }

                DiagnosticLog.Write("sync", $"unexpected sync response without sync_results conv={conversationId} status={itemStatus ?? "null"}");
                PublishStatus(generation, CloudSyncState.Error, "当前对话同步失败");
                return new(false, itemStatus ?? "failed", itemRev);
            }

            PublishStatus(generation, CloudSyncState.Error, "当前对话同步冲突，请重试");
            return new(false, "conflict", null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            DiagnosticLog.Write("sync", $"conversation sync failed type={ex.GetType().Name}");
            PublishStatus(generation, CloudSyncState.Error, $"当前对话同步失败：{ex.Message}");
            throw;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>
    /// On version conflict, preserve server's newer turns and edits while applying any local
    /// terminal stream_run outcome (replacing an in-flight placeholder or appending a newly finished turn).
    /// </summary>
    private static (JsonArray Merged, bool NeedsReupload) MergeCloudConflictMessages(
        JsonArray serverMessages,
        JsonArray localMessages,
        string? targetRunId)
    {
        var merged = new JsonArray();
        foreach (var node in serverMessages)
            if (node is not null) merged.Add(node.DeepClone());

        var needsReupload = false;
        for (var i = 0; i < localMessages.Count; i++)
        {
            if (localMessages[i] is not JsonObject localNode) continue;
            var runId = GetCloudRunId(localNode);
            if (string.IsNullOrWhiteSpace(runId) || !IsTerminalRun(GetCloudRunStatus(localNode))) continue;
            if (!string.IsNullOrWhiteSpace(targetRunId) && !string.Equals(runId, targetRunId, StringComparison.Ordinal))
                continue;

            var serverIndex = -1;
            for (var j = merged.Count - 1; j >= 0; j--)
            {
                if (merged[j] is JsonObject sm && string.Equals(GetCloudRunId(sm), runId, StringComparison.Ordinal))
                {
                    serverIndex = j;
                    break;
                }
            }
            if (serverIndex >= 0 && merged[serverIndex] is JsonObject serverMsg)
            {
                if (GetCloudRunStatus(serverMsg) == "streaming")
                {
                    merged[serverIndex] = localNode.DeepClone();
                    needsReupload = true;
                }
                continue;
            }

            // Local finished a turn whose placeholder never reached cloud; append if prior history tail matches.
            if (i >= 1 && i - 1 == merged.Count
                && localMessages[i - 1] is JsonObject userMsg
                && userMsg["role"]?.GetValue<string>() == "user"
                && (merged.Count == 0
                    || (localMessages[i - 2] is JsonObject localPrev && merged[^1] is JsonObject remotePrev
                        && MessagesAnchorMatches(localPrev, remotePrev))))
            {
                merged.Add(userMsg.DeepClone());
                merged.Add(localNode.DeepClone());
                needsReupload = true;
            }
        }
        return (merged, needsReupload);
    }

    private static bool MessagesAnchorMatches(JsonObject localMsg, JsonObject remoteMsg)
    {
        var localRunId = GetCloudRunId(localMsg);
        var remoteRunId = GetCloudRunId(remoteMsg);
        if (!string.IsNullOrWhiteSpace(localRunId) || !string.IsNullOrWhiteSpace(remoteRunId))
            return string.Equals(localRunId, remoteRunId, StringComparison.Ordinal);
        return string.Equals(localMsg["role"]?.GetValue<string>(), remoteMsg["role"]?.GetValue<string>(), StringComparison.Ordinal)
            && JsonNode.DeepEquals(localMsg["content"], remoteMsg["content"]);
    }

    private static JsonObject? FindCloudRun(JsonArray messages, string runId) =>
        messages.OfType<JsonObject>().LastOrDefault(message => message["role"]?.GetValue<string>() == "assistant"
            && string.Equals(GetCloudRunId(message), runId, StringComparison.Ordinal));

    private static bool IsTerminalRun(string? status) => status is "completed" or "stopped" or "error" or "lost";
    private static string? GetCloudRunId(JsonObject message) => ((message["meta"] as JsonObject)?["stream_run"] as JsonObject)?["id"]?.GetValue<string>();
    private static string? GetCloudRunStatus(JsonObject message) => ((message["meta"] as JsonObject)?["stream_run"] as JsonObject)?["status"]?.GetValue<string>();

    public async Task PushDeletedConversationsAsync(IReadOnlyList<string> conversationIds, CancellationToken ct = default)
    {
        if (conversationIds.Count == 0) return;
        var generation = _auth.SessionGeneration;
        var username = _auth.CurrentUsername;
        if (!IsCurrentAccount(generation, username)) return;

        await _syncGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var jwt = _auth.CurrentJwt;
            if (string.IsNullOrWhiteSpace(jwt) || !IsCurrentAccount(generation, username)) return;
            if (bool.TryParse(_settings.Get(SyncEnabledKey), out var enabled) && !enabled) return;

            var accountBinding = await Task.Run(() => EnforceAccountBindingForSession(generation), ct).ConfigureAwait(false);
            if (!IsCurrentAccount(generation, username) || accountBinding.PurgedConversationCount > 0) return;

            var candidates = await Task.Run(() => conversationIds.Distinct(StringComparer.Ordinal)
                .Select(id => _conversations.GetCloudVersion(id, ConversationSyncPrefix))
                .OfType<CloudConversationVersion>()
                .Where(version => version.Row.DeletedAt is not null && IsCloudSyncable(version.Row)
                    && version.Changes != CloudChanges.None).ToArray(), ct).ConfigureAwait(false);
            if (candidates.Length == 0 || !IsCurrentAccount(generation, username)) return;

            PublishStatus(generation, CloudSyncState.Syncing, "正在同步删除...");
            var deleted = await SyncDeletionsAsync(jwt, candidates, generation, ct).ConfigureAwait(false);
            if (deleted.Count > 0) _settings.Remove(ListEtagKey);
            PublishStatus(generation, deleted.Count > 0 ? CloudSyncState.Success : CloudSyncState.Idle,
                deleted.Count > 0 ? "删除已同步" : string.Empty);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            DiagnosticLog.Write("sync", $"delete sync failed type={ex.GetType().Name}");
            PublishStatus(generation, CloudSyncState.Error, $"删除同步失败：{ex.Message}");
            throw;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<string?> TryGenerateAiTitleAsync(string conversationId, CancellationToken ct)
    {
        var generation = _auth.SessionGeneration;
        var revision = _conversations.GetCloudRevision(conversationId);
        if (revision is null) return null;
        if (!string.IsNullOrWhiteSpace(_settings.Get(TitleGeneratedKey(conversationId)))) return null;

        var row = _conversations.Get(conversationId);
        if (row is null || row.DeletedAt is not null) return null;
        if (!IsCloudSyncable(row)) return null;

        var rows = _messages.List(conversationId);
        if (rows.Count < 2 || rows.Count > 2) return null;

        var user = rows.FirstOrDefault(message => message.Role == "user");
        var assistant = rows.FirstOrDefault(message => message.Role == "assistant");
        if (string.IsNullOrWhiteSpace(user?.Content) || string.IsNullOrWhiteSpace(assistant?.Content))
            return null;

        var title = await GenerateMolaGptTitleAsync(user.Content, assistant.Content, ct)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(title)) return null;

        // Preserve a manual rename/deletion that happened while the title request
        // was in flight. This also keeps the local and cloud title paths consistent.
        var latest = _conversations.Get(conversationId);
        if (latest is null
            || latest.DeletedAt is not null
            || !IsCloudSyncable(latest)
            || !string.Equals(latest.Title, row.Title, StringComparison.Ordinal))
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return ApplyCloudSnapshot(generation, conversationId, revision,
            latest with { Title = title, UpdatedAt = Math.Max(latest.UpdatedAt, now) }, null,
            new Dictionary<string, string?> { [TitleGeneratedKey(conversationId)] = "true" }, ct) ? title : null;
    }

    /// <summary>Calls the authenticated MolaGPT title endpoint without changing
    /// any conversation row. Used by cloud Chat and local account Work alike.</summary>
    public async Task<string?> GenerateMolaGptTitleAsync(
        string userText,
        string assistantText,
        CancellationToken ct = default)
    {
        var jwt = _auth.CurrentJwt;
        if (string.IsNullOrWhiteSpace(jwt)
            || string.IsNullOrWhiteSpace(userText)
            || string.IsNullOrWhiteSpace(assistantText))
        {
            return null;
        }

        userText = ChatMessageText.StripSystemHints(userText);
        assistantText = ChatMessageText.StripSystemHints(assistantText);
        if (string.IsNullOrWhiteSpace(userText) || string.IsNullOrWhiteSpace(assistantText))
            return null;

        var assistantPreview = assistantText.Length <= 1000
            ? assistantText
            : assistantText[..1000];

        var endpoint = NetworkSecurity.RequireHttps(new Uri(TitleEndpoint), "MolaGPT 标题生成");
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new
            {
                messages = new object[]
                {
                    new
                    {
                        role = "system",
                        content = "你是一个专门生成对话标题的助手。请根据用户的问题和AI的回答，请根据对话内容生成中文标题，必须极度简短，标点符号省略，最长不得超过14个字符。只返回标题本身，不要有任何其他内容、标点符号、引号或解释。"
                    },
                    new
                    {
                        role = "user",
                        content = $"用户问题：{userText}\n\nAI回答：{assistantPreview}\n\n请为这段对话生成一个简洁的标题（不超过14个字）："
                    }
                },
                max_tokens = 30
            }, options: JsonOptions)
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        var result = await resp.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct).ConfigureAwait(false);
        if (result is null || result["success"]?.GetValue<bool>() == false) return null;
        return ExtractGeneratedTitle(result);
    }

    // Explicit sign-out with cloud sync enabled only. Token expiry retains
    // local history so reauthentication as the same user is seamless.
    public int CleanupLocalOfficialHistoryForLogout()
    {
        if (!string.IsNullOrWhiteSpace(_auth.CurrentJwt)) return 0;
        var purged = PurgeLocalOfficialConversations();
        _settings.Remove(LastSyncKey);
        _settings.Remove(ListEtagKey);
        return purged.Count;
    }

    public int CleanupLocalPlaceholdersForLogout()
    {
        var deletedIds = _conversations.HardDeleteEmptyByProvider(MolaGptProviderIds.Proxy);
        foreach (var id in deletedIds)
        {
            _settings.Remove(ConversationSyncKey(id));
            _settings.Remove(CloudMetadataKey(id));
            _settings.Remove(DetailRefreshKey(id));
            _settings.Remove(DetailParserVersionKey(id));
            _settings.Remove(TitleGeneratedKey(id));
        }

        if (deletedIds.Count > 0)
            LocalConversationsChanged?.Invoke(this, EventArgs.Empty);

        return deletedIds.Count;
    }

    /// <summary>
    /// Ensures local MolaGPT data belongs to the currently logged-in account.
    /// If the stored binding names a different account, the previous account's
    /// local conversations and all sync bookkeeping are purged so the upcoming
    /// sync starts clean for the new account. The binding is written immediately
    /// after adopting or purging. No-op when the account matches or no username
    /// is available yet (e.g. token applied but profile not fetched).
    /// </summary>
    private AccountBindingResult EnforceAccountBinding()
    {
        var current = _auth.CurrentUsername;
        if (string.IsNullOrWhiteSpace(current)) return AccountBindingResult.Empty;

        var bound = _settings.Get(BoundAccountKey);
        if (string.Equals(bound, current, StringComparison.Ordinal)) return AccountBindingResult.Empty;

        // Missing binding after an interactive login means older local rows
        // have unknown ownership. Never upload them to a newly signed-in user.
        // Already-signed-in upgrades were adopted at app startup instead.
        var purged = PurgeLocalOfficialConversations();
        _settings.Remove(LastSyncKey);
        _settings.Remove(ListEtagKey);
        _settings.Set(BoundAccountKey, current);
        return new AccountBindingResult(purged.Count, purged);
    }

    private AccountBindingResult EnforceAccountBindingForSession(long generation)
    {
        var result = AccountBindingResult.Empty;
        if (!_auth.TryCommitForSession(generation, () =>
            {
                result = EnforceAccountBinding();
                return true;
            }))
            ThrowIfAccountGenerationChanged(generation);
        return result;
    }

    private IReadOnlyList<string> PurgeLocalOfficialConversations()
    {
        var purged = _conversations.PurgeAllByProvider(MolaGptProviderIds.Proxy);
        foreach (var id in purged)
            ForgetPurgedConversation(id);
        if (purged.Count > 0)
            LocalConversationsChanged?.Invoke(this, EventArgs.Empty);
        return purged;
    }

    private IReadOnlyList<ConversationUpload> BuildConversationUploads(IEnumerable<CloudConversationVersion> versions)
    {
        return versions.Select(version => BuildConversationUpload(version, includeMessages: false))
            .OfType<ConversationUpload>().ToList();
    }

    private ConversationUpload? BuildConversationUpload(CloudConversationVersion version, bool includeMessages)
    {
        var row = version.Row;
        if (row.DeletedAt is not null || version.Changes == CloudChanges.None) return null;

        // Existing rows with a title/pin edit still use metadata-only sync.
        // New rows and changes to the active message path need a body — including
        // initial streaming placeholders carrying meta.stream_run so Web can discover them.
        var sendMessages = includeMessages || version.Changes.HasFlag(CloudChanges.Messages)
            || string.IsNullOrWhiteSpace(version.SyncTimestamp);
        var messages = sendMessages || NeedsGeneratedTitle(row) ? _messages.List(row.Id) : [];
        if (sendMessages && messages.Count == 0) return null;
        if (_conversations.GetCloudRevision(row.Id) != version.Revision) return null;
        var uploadRow = messages.Count > 0 ? EnsureGeneratedTitle(row, messages) : row;
        var metadata = ToCloudMetadata(uploadRow);
        var storedRev = !sendMessages && metadata["content_rev"] is JsonValue remoteRev
            ? remoteRev.GetValue<string>() : _settings.Get(ContentRevKey(row.Id));
        string? baseContentRev = !string.IsNullOrWhiteSpace(storedRev)
            ? storedRev
            : (string.IsNullOrWhiteSpace(version.SyncTimestamp) ? string.Empty : null);
        return new ConversationUpload(version, uploadRow, metadata,
            sendMessages ? ToCloudMessages(messages) : new JsonArray(), baseContentRev);
    }

    private CloudMetadataMergeResult MergeServerMetadata(
        JsonObject syncResult, JsonArray serverList, string syncTimestamp, long sessionGeneration, string? sessionAccount,
        IReadOnlyDictionary<string, CloudConversationVersion> versions, IReadOnlySet<string> superseded, CancellationToken ct)
    {
        ThrowIfAccountChanged(sessionGeneration, sessionAccount);
        var upserted = 0;
        var remoteDeleted = 0;
        var fullyMerged = true;
        var changedRows = new List<ConversationRow>();
        var removedIds = new List<string>();

        if (syncResult["updated_content"] is JsonArray updatedContent)
        {
            foreach (var node in updatedContent.OfType<JsonObject>())
            {
                ThrowIfAccountGenerationChanged(sessionGeneration);
                if (node["metadata"] is not JsonObject metadata) continue;
                var id = metadata["id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(id)) continue;

                var version = versions.GetValueOrDefault(id);
                if (version is not null && version.Changes != CloudChanges.None) continue;
                var existing = version?.Row;
                var remoteUpdated = ParseCloudTimestamp(metadata["updated_at"] ?? metadata["time"]);
                if (existing?.DeletedAt is { } deleted && deleted >= remoteUpdated
                    || existing is not null && remoteUpdated > 0 && existing.UpdatedAt > remoteUpdated
                    && _messages.HasActiveMessages(id))
                    continue;
                var row = ToLocalConversation(id, metadata, existing);
                var rows = node["messages"] is JsonArray { Count: > 0 } messages
                    ? ToLocalMessages(id, messages).ToArray() : null;
                if (!ApplyCloudSnapshot(sessionGeneration, id, version?.Revision, row,
                        rows, CloudMetadataChanges(id, metadata, syncTimestamp), ct, CloudChanges.None))
                {
                    fullyMerged = false;
                    continue;
                }
                changedRows.Add(row);
                upserted++;
            }
        }

        var serverIds = new HashSet<string>(StringComparer.Ordinal);
        var merged = 0;
        foreach (var node in serverList)
        {
            ThrowIfAccountGenerationChanged(sessionGeneration);
            if (node is not JsonObject metadata) continue;
            var id = metadata["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id)) continue;
            serverIds.Add(id);

            var version = versions.GetValueOrDefault(id);
            if (version is not null && version.Changes != CloudChanges.None && !superseded.Contains(id)) continue;
            var existing = version?.Row;
            var serverUpdatedAt = ParseCloudTimestamp(metadata["updated_at"] ?? metadata["time"]);
            var serverContentRev = metadata["content_rev"]?.GetValue<string>();
            var localContentRev = _settings.Get(ContentRevKey(id));
            var contentRevChanged = !string.IsNullOrWhiteSpace(serverContentRev)
                && !string.IsNullOrWhiteSpace(localContentRev)
                && !string.Equals(serverContentRev, localContentRev, StringComparison.Ordinal);
            if (HasNewerLocalMetadata(existing, serverUpdatedAt) && !contentRevChanged)
            {
                if (existing?.DeletedAt is null && metadata["thinking"] is JsonObject preference)
                {
                    var local = LoadCloudMetadata(id) ?? new JsonObject();
                    if ((preference["updated_at"]?.GetValue<long>() ?? 0) > (local["thinking"]?["updated_at"]?.GetValue<long>() ?? 0))
                    {
                        local["thinking"] = preference.DeepClone();
                        ApplyCloudSnapshot(sessionGeneration, id, version?.Revision, null, null,
                            new Dictionary<string, string?> { [CloudMetadataKey(id)] = local.ToJsonString(JsonOptions) }, ct, CloudChanges.None);
                    }
                }
                continue;
            }

            var shouldRefreshDetail = existing is { DeletedAt: null }
                && (serverUpdatedAt > existing.UpdatedAt || contentRevChanged)
                && _messages.HasActiveMessages(id);

            var row = ToLocalConversation(id, metadata, existing);
            var changes = CloudMetadataChanges(id, metadata, syncTimestamp);
            if (shouldRefreshDetail)
                changes[DetailRefreshKey(id)] = serverUpdatedAt.ToString(CultureInfo.InvariantCulture);
            else if (!string.IsNullOrWhiteSpace(serverContentRev) && existing is null)
                changes[ContentRevKey(id)] = serverContentRev;
            if (!ApplyCloudSnapshot(sessionGeneration, id, version?.Revision, row, null, changes, ct, CloudChanges.None))
            {
                fullyMerged = false;
                continue;
            }
            changedRows.Add(row);
            merged++;
        }

        foreach (var version in versions.Values)
        {
            ThrowIfAccountGenerationChanged(sessionGeneration);
            var row = version.Row;
            if (row.DeletedAt is not null || version.Changes != CloudChanges.None) continue;
            if (string.IsNullOrWhiteSpace(version.SyncTimestamp) || serverIds.Contains(row.Id)) continue;

            if (!_auth.TryCommitForSession(sessionGeneration, () =>
                string.Equals(_settings.Get(ConversationSyncKey(row.Id)), version.SyncTimestamp, StringComparison.Ordinal)
                && _conversations.TryApplyCloudSnapshot(row.Id, version.Revision,
                    row with { DeletedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, null,
                    DeletedConversationChanges(row.Id), ct, CloudChanges.None)))
            {
                fullyMerged = false;
                continue;
            }
            removedIds.Add(row.Id);
            remoteDeleted++;
        }

        return new CloudMetadataMergeResult(upserted + merged, remoteDeleted, changedRows, removedIds, fullyMerged);
    }

    private static bool HasNewerLocalMetadata(ConversationRow? row, long serverUpdatedAt) =>
        row is not null && (row.DeletedAt ?? row.UpdatedAt) >= serverUpdatedAt;

    private static bool HasServerMetadata(JsonObject syncResult) =>
        syncResult["full_metadata_list"] is JsonArray { Count: > 0 };

    private async Task<(JsonObject Result, string Cursor)> PostFullSyncAsync(string jwt, string cursor, JsonArray dirty,
        CancellationToken ct, IProgress<string>? progress = null, string? listEtag = null)
    {
        var payload = new JsonObject
        {
            ["action"] = "full_sync",
            ["last_sync_timestamp"] = cursor,
            ["dirty_conversations"] = dirty
        };
        if (dirty.Count == 0)
            payload["list_etag"] = listEtag ?? string.Empty;
        var result = await PostSyncAsync(jwt, payload, ct, progress).ConfigureAwait(false);
        var nextCursor = result["new_sync_timestamp"]?.GetValue<string>();
        if (result["success"]?.GetValue<bool>() != true || nextCursor is null || ToUnixMilliseconds(nextCursor) <= 0)
            throw new InvalidDataException("云同步返回缺少有效的确认时间。");
        return (result, nextCursor);
    }

    private static string DetailRefreshKey(string conversationId) => DetailRefreshPrefix + conversationId;

    private static string DetailParserVersionKey(string conversationId) => DetailParserVersionPrefix + conversationId;

    private static string TitleGeneratedKey(string conversationId) => TitleGeneratedPrefix + conversationId;

    private async Task<JsonObject?> FetchConversationAsync(string jwt, string conversationId, CancellationToken ct)
    {
        try
        {
            var result = await PostSyncAsync(jwt, new JsonObject
            {
                ["action"] = "fetch_conversation",
                ["conversation_id"] = conversationId
            }, ct).ConfigureAwait(false);

            return result["conversation"] as JsonObject;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task DeleteCloudConversationsAsync(string jwt, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var array = new JsonArray();
        foreach (var id in ids) array.Add(id);

        var result = await PostSyncAsync(jwt, new JsonObject
        {
            ["action"] = "delete",
            ["conversation_ids"] = array
        }, ct).ConfigureAwait(false);
        if (result["success"]?.GetValue<bool>() != true)
            throw new InvalidOperationException("云端没有确认对话删除。");
    }

    private async Task<IReadOnlySet<string>> SyncDeletionsAsync(string jwt,
        IReadOnlyList<CloudConversationVersion> versions, long generation, CancellationToken ct)
    {
        var deletions = versions.Where(version => version.Row.DeletedAt is not null && IsCloudSyncable(version.Row)
            && IsDeletionPendingUndo?.Invoke(version.Row.Id) != true
            && _conversations.GetCloudRevision(version.Row.Id) == version.Revision).ToArray();
        var pending = deletions.Where(version => version.Changes != CloudChanges.None).ToArray();
        ThrowIfAccountGenerationChanged(generation);
        if (pending.Length > 0)
            await DeleteCloudConversationsAsync(jwt, pending.Select(version => version.Row.Id).ToArray(), ct)
                .ConfigureAwait(false);
        ThrowIfAccountGenerationChanged(generation);

        var confirmed = deletions.Where(version => version.Changes == CloudChanges.None)
            .Select(version => version.Row.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var version in pending)
        {
            var id = version.Row.Id;
            if (ApplyCloudSnapshot(generation, id, version.Revision, null, null, DeletedConversationChanges(id), ct,
                    CloudChanges.None))
                confirmed.Add(id);
        }
        return confirmed;
    }

    private async Task<JsonObject> PostSyncAsync(
        string jwt,
        JsonObject payload,
        CancellationToken ct,
        IProgress<string>? progress = null)
    {
        var endpoint = NetworkSecurity.RequireHttps(new Uri(Endpoint), "MolaGPT 云同步");
        var json = payload.ToJsonString(JsonOptions);

        HttpResponseMessage resp;
        if (Encoding.UTF8.GetByteCount(json) >= ChunkSize)
        {
            try
            {
                resp = await SendChunkedAsync(endpoint, jwt, payload, json, ct, progress).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                progress?.Report("分块上传失败，正在改用普通同步请求...");
                using var fallbackReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                fallbackReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                resp = await _http.SendAsync(fallbackReq, ct).ConfigureAwait(false);
            }
        }
        else
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new HttpRequestException($"云同步请求失败：HTTP {(int)resp.StatusCode} {body}", null, resp.StatusCode);
            }

            var result = await resp.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("云同步返回为空。");
            if (result["success"]?.GetValue<bool>() == false)
            {
                var message = result["message"]?.GetValue<string>() ?? "云同步失败。";
                throw new InvalidOperationException(message);
            }

            return result;
        }
    }

    private async Task<HttpResponseMessage> SendChunkedAsync(
        Uri endpoint,
        string jwt,
        JsonObject payload,
        string json,
        CancellationToken ct,
        IProgress<string>? progress)
    {
        var chunks = SplitUtf8Chunks(json, ChunkSize).ToList();
        var totalChunks = chunks.Count;
        progress?.Report($"同步数据较大，正在初始化分块上传 0/{totalChunks}...");

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new
            {
                action = "initiate_chunked_sync",
                total_chunks = totalChunks,
                last_sync_timestamp = payload["last_sync_timestamp"]?.GetValue<string>() ?? EpochIso
            })
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        using var initResp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        initResp.EnsureSuccessStatusCode();
        var init = await initResp.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("分块上传初始化失败。");
        var uploadId = init["upload_id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(uploadId))
            throw new InvalidOperationException(init["message"]?.GetValue<string>() ?? "分块上传初始化失败。");

        for (var chunkIndex = 0; chunkIndex < totalChunks; chunkIndex++)
        {
            var chunk = chunks[chunkIndex];

            progress?.Report($"正在上传同步数据 {chunkIndex + 1}/{totalChunks}...");
            using var chunkReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(chunk, Encoding.UTF8, "application/json")
            };
            chunkReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            chunkReq.Headers.TryAddWithoutValidation("X-Upload-Id", uploadId);
            chunkReq.Headers.TryAddWithoutValidation("X-Chunk-Index", chunkIndex.ToString(CultureInfo.InvariantCulture));
            chunkReq.Headers.TryAddWithoutValidation("X-Total-Chunks", totalChunks.ToString(CultureInfo.InvariantCulture));

            using var chunkResp = await _http.SendAsync(chunkReq, ct).ConfigureAwait(false);
            chunkResp.EnsureSuccessStatusCode();
            var chunkResult = await chunkResp.Content.ReadFromJsonAsync<JsonObject>(cancellationToken: ct).ConfigureAwait(false);
            if (chunkResult?["success"]?.GetValue<bool>() == false)
                throw new InvalidOperationException(chunkResult["message"]?.GetValue<string>() ?? $"分块 {chunkIndex + 1} 上传失败。");
        }

        progress?.Report("正在合并云端分块...");
        var finalReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new { action = "complete_chunked_sync" })
        };
        finalReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        finalReq.Headers.TryAddWithoutValidation("X-Upload-Id", uploadId);
        return await _http.SendAsync(finalReq, ct).ConfigureAwait(false);
    }

    private static IEnumerable<string> SplitUtf8Chunks(string text, int byteLimit)
    {
        var start = 0;
        while (start < text.Length)
        {
            var bytes = 0;
            var index = start;
            while (index < text.Length)
            {
                var charLen = char.IsHighSurrogate(text[index]) && index + 1 < text.Length ? 2 : 1;
                var charBytes = Encoding.UTF8.GetByteCount(text.AsSpan(index, charLen));
                if (bytes > 0 && bytes + charBytes > byteLimit) break;
                bytes += charBytes;
                index += charLen;
                if (bytes >= byteLimit) break;
            }

            if (index == start) index++;
            yield return text[start..index];
            start = index;
        }
    }

    private static string? ExtractGeneratedTitle(JsonObject result)
    {
        var title = result["title"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(title)
            && result["choices"] is JsonArray choices
            && choices.FirstOrDefault() is JsonObject choice
            && choice["message"] is JsonObject message)
        {
            title = message["content"]?.GetValue<string>();
        }

        return ConversationTitleText.CleanGeneratedTitle(title);
    }

    private JsonObject ToCloudMetadata(ConversationRow row)
    {
        var metadata = LoadCloudMetadata(row.Id) ?? new JsonObject();
        var created = ToIso(row.CreatedAt);
        var updated = ToIso(row.UpdatedAt);

        metadata["id"] = row.Id;
        metadata["title"] = string.IsNullOrWhiteSpace(row.Title) ? "新对话" : row.Title;
        metadata["time"] = created;
        metadata["updated_at"] = updated;
        if (!string.IsNullOrWhiteSpace(row.ModelId)) metadata["model"] = row.ModelId;
        else metadata.Remove("model");
        if (row.Pinned) metadata["pinned"] = true;
        else metadata.Remove("pinned");
        return metadata;
    }

    private static bool NeedsGeneratedTitle(ConversationRow row) =>
        string.IsNullOrWhiteSpace(row.Title) || row.Title == "新对话";

    private static ConversationRow EnsureGeneratedTitle(ConversationRow row, IReadOnlyList<MessageRow> rows)
    {
        if (!NeedsGeneratedTitle(row)) return row;

        var firstUser = rows.FirstOrDefault(message => message.Role == "user");
        var title = ConversationTitleText.GenerateTitle(firstUser?.Content);
        if (title == row.Title) return row;

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return row with
        {
            Title = title,
            UpdatedAt = Math.Max(row.UpdatedAt, now)
        };
    }

    private static bool IsStreamingCheckpoint(MessageRow row)
    {
        if (row.Role != ChatMessage.RoleAssistant || string.IsNullOrWhiteSpace(row.Meta)) return false;
        try
        {
            using var meta = JsonDocument.Parse(row.Meta);
            return meta.RootElement.ValueKind == JsonValueKind.Object
                && meta.RootElement.TryGetProperty("streaming", out var streaming)
                && streaming.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    public static JsonObject ToCloudMessageJson(MessageRow row) =>
        ToCloudMessages([row])[0]?.DeepClone() as JsonObject ?? new JsonObject { ["role"] = row.Role, ["content"] = row.Content, ["timestamp"] = row.CreatedAt };

    private static JsonArray ToCloudMessages(IReadOnlyList<MessageRow> rows)
    {
        var array = new JsonArray();
        foreach (var row in rows)
        {
            var splitThinking = ChatMessageText.SplitInlineThinking(row.Content);
            var content = splitThinking.Visible;
            JsonArray? toolCalls = null;
            JsonArray? thinkingSegments = null;
            var message = new JsonObject
            {
                ["role"] = row.Role,
                ["content"] = content,
                ["timestamp"] = row.CreatedAt
            };

            string? thinkingText = splitThinking.Thinking;
            if (!string.IsNullOrWhiteSpace(row.Meta))
            {
                try
                {
                    using var doc = JsonDocument.Parse(row.Meta);
                    if (JsonNode.Parse(row.Meta) is JsonObject metaNode)
                    {
                        var streamRun = metaNode["stream_run"] as JsonObject;
                        var streamModelId = streamRun?["model"]?.GetValue<string>();
                        var modelLabel = metaNode["model"]?.GetValue<string>()
                            ?? streamRun?["model_label"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(streamModelId))
                            message["model"] = streamModelId;
                        if (!string.IsNullOrWhiteSpace(modelLabel))
                            message["model_label"] = modelLabel;

                        if (metaNode["content_parts"] is JsonNode contentParts)
                            message["content"] = contentParts.DeepClone();
                        if (metaNode["tool_calls"] is JsonArray toolCallsNode)
                            toolCalls = toolCallsNode.DeepClone() as JsonArray;
                        if (metaNode["thinking_segments"] is JsonArray thinkingSegmentsNode)
                            thinkingSegments = thinkingSegmentsNode.DeepClone() as JsonArray;
                        metaNode.Remove("model");
                        metaNode.Remove("thinking");
                        metaNode.Remove("provider");
                        metaNode.Remove("content_parts");
                        (metaNode["error"] as JsonObject)?.Remove("raw_details");
                        if (metaNode["retry"] is JsonObject retry && retry["attempts"] is JsonArray attempts)
                            foreach (var attempt in attempts.OfType<JsonObject>())
                                (attempt["error"] as JsonObject)?.Remove("raw_details");
                        if (metaNode.Count > 0)
                            message["meta"] = metaNode.DeepClone();
                    }
                    if (doc.RootElement.TryGetProperty("thinking", out var thinking) && thinking.ValueKind == JsonValueKind.String)
                        thinkingText = MergeThinking(thinking.GetString(), thinkingText);
                }
                catch (JsonException) { }
            }

            var canUseTimelineContent = message["content"] is not JsonArray;
            if (canUseTimelineContent && HasTimelineItems(toolCalls, thinkingSegments))
            {
                message["content"] = BuildWebTimelineContent(content, toolCalls, thinkingSegments);
            }
            else if (!string.IsNullOrWhiteSpace(thinkingText))
            {
                message["content"] = BuildWebCompatibleThinkingContent(content, thinkingText);
            }

            array.Add(message);
        }

        return array;
    }

    private static bool HasTimelineItems(JsonArray? toolCalls, JsonArray? thinkingSegments) =>
        (toolCalls is { Count: > 0 }) || (thinkingSegments is { Count: > 0 });

    private static string BuildWebTimelineContent(string visible, JsonArray? toolCalls, JsonArray? thinkingSegments)
    {
        var events = new List<CloudTimelineItem>();
        var order = 0;

        if (thinkingSegments is not null)
        {
            foreach (var node in thinkingSegments)
            {
                if (node is not JsonObject item) continue;
                var source = ReadString(item, "source");
                if (string.IsNullOrWhiteSpace(source)) continue;
                var hasExplicitToolCalls = toolCalls is { Count: > 0 };
                events.Add(new CloudTimelineItem(
                    ReadInt(item, "content_offset", "contentOffset") ?? 0,
                    ReadInt(item, "timeline_index", "timelineIndex") ?? order,
                    order++,
                    BuildWebThink(source!, emitEmbeddedTools: !hasExplicitToolCalls)));
            }
        }

        if (toolCalls is not null)
        {
            foreach (var node in toolCalls)
            {
                if (node is not JsonObject item) continue;
                var markup = BuildWebToolMarkup(item);
                if (string.IsNullOrWhiteSpace(markup)) continue;
                events.Add(new CloudTimelineItem(
                    ReadInt(item, "content_offset", "contentOffset") ?? 0,
                    ReadInt(item, "timeline_index", "timelineIndex") ?? order,
                    order++,
                    markup));
            }
        }

        if (events.Count == 0) return visible;

        var body = visible ?? string.Empty;
        var builder = new StringBuilder();
        var cursor = 0;
        foreach (var item in events
                     .OrderBy(e => Math.Clamp(e.ContentOffset, 0, body.Length))
                     .ThenBy(e => e.TimelineIndex)
                     .ThenBy(e => e.Order))
        {
            var offset = Math.Clamp(item.ContentOffset, 0, body.Length);
            if (offset > cursor)
            {
                builder.Append(body, cursor, offset - cursor);
                cursor = offset;
            }
            builder.Append(item.Markup);
        }

        if (cursor < body.Length)
            builder.Append(body, cursor, body.Length - cursor);

        return builder.ToString().Trim();
    }

    private static string BuildWebThink(string source, bool emitEmbeddedTools = true)
    {
        var thinking = source.Trim();
        if (string.IsNullOrWhiteSpace(thinking)) return string.Empty;
        var literals = MarkdownSource.LiteralSpans(thinking);
        var firstTool = FindNextWebToolMarker(thinking, 0, literals);
        if (firstTool < 0)
            return "\n\n<think>\n" + thinking + "\n</think>\n\n";

        var builder = new StringBuilder();
        var pos = 0;

        void AppendThinkingText(string text)
        {
            var clean = text.Trim();
            if (string.IsNullOrWhiteSpace(clean)) return;
            builder.Append("\n\n<think>\n").Append(clean).Append("\n</think>\n\n");
        }

        while (pos < thinking.Length)
        {
            var next = FindNextWebToolMarker(thinking, pos, literals);
            if (next < 0)
            {
                AppendThinkingText(thinking[pos..]);
                break;
            }

            if (next > pos)
                AppendThinkingText(thinking[pos..next]);

            var end = FindWebTimelineMarkerEnd(thinking, next);
            if (end < 0)
            {
                AppendThinkingText(thinking[next..]);
                break;
            }

            if (emitEmbeddedTools)
                builder.Append("\n\n").Append(thinking[next..end].Trim()).Append("\n\n");
            pos = end;
        }

        return builder.ToString();
    }

    private static string BuildWebCompatibleThinkingContent(string visible, string thinking)
    {
        var trimmedThinking = thinking.Trim();
        var trimmedVisible = visible.TrimStart();
        var thinkingMarkup = BuildWebThink(trimmedThinking).Trim();
        if (string.IsNullOrWhiteSpace(trimmedVisible))
            return thinkingMarkup;

        return thinkingMarkup + "\n\n" + trimmedVisible;
    }

    private static string BuildWebToolMarkup(JsonObject tool)
    {
        var name = ReadString(tool, "name") ?? "tool";
        var phase = MapWebToolPhase(ReadString(tool, "status"));
        var label = ReadString(tool, "label");
        if (string.IsNullOrWhiteSpace(label))
            label = ReadableToolLabel(name, phase);

        var toolType = WebToolType(name);
        var identity = WebToolIdentity(tool);
        if (toolType == "web_search")
            return BuildWebSearchMarkup(SearchChipsFromTool(tool, label!), phase, identity);

        var extraClass = toolType == "image-gen" ? " tool-image-blockquote" : string.Empty;
        var dsBody = new StringBuilder();
        var args = ReadString(tool, "arguments_json", "argumentsJson");
        if (!string.IsNullOrWhiteSpace(args))
            dsBody.Append("**参数：**\n\n```json\n").Append(args).Append("\n```\n");
        var result = ReadString(tool, "result_preview_json", "resultPreviewJson");
        if (!string.IsNullOrWhiteSpace(result))
        {
            if (dsBody.Length > 0) dsBody.Append('\n');
            dsBody.Append(result);
        }

        return "\n\n<blockquote" + identity + " class=\"tool-status " + phase + extraClass + "\"><p>" + EscapeHtml(label!) + "</p></blockquote>\n\n"
               + "<DSanalysis" + identity + " data-tool-type=\"" + toolType + "\" data-analysis-phase=\"" + phase + "\">"
               + dsBody
               + "</DSanalysis>\n\n";
    }

    private static string WebToolIdentity(JsonObject tool)
    {
        if (ReadString(tool, "id") is not { Length: > 0 } id) return string.Empty;
        var builder = new StringBuilder();
        builder.Append(" data-tool-call=\"").Append(EscapeHtml(id))
            .Append("\" data-tool-name=\"").Append(EscapeHtml(ReadString(tool, "name") ?? "tool")).Append('"');
        if (ReadString(tool, "slides_id", "slidesId") is { Length: > 0 } slidesId)
            builder.Append(" data-slides-id=\"").Append(EscapeHtml(slidesId)).Append('"');
        if (ReadInt(tool, "slides_revision", "slidesRevision") is > 0 and var revision)
            builder.Append(" data-slides-revision=\"").Append(revision).Append('"');
        return builder.ToString();
    }

    private static string BuildWebSearchMarkup(IReadOnlyList<SearchChip> chips, string phase, string identity)
    {
        var safePhase = phase is "completed" or "error" or "analyzing" ? phase : "completed";
        var chipHtml = new StringBuilder();
        var renderChips = chips.Count == 0
            ? new[] { new SearchChip("联网搜索", Array.Empty<string>()) }
            : chips;
        foreach (var chip in renderChips)
        {
            chipHtml.Append("<span class=\"tool-search-chip\"><span class=\"tool-search-chip-icon\" aria-hidden=\"true\"><i class=\"fas fa-search\"></i></span>")
                .Append("<span class=\"tool-search-chip-text\">").Append(EscapeHtml(chip.Text)).Append("</span>");
            foreach (var badge in chip.Badges)
            {
                chipHtml.Append("<span class=\"tool-search-chip-badge\"><span class=\"tool-search-chip-badge-icon\"><i class=\"")
                    .Append(SearchBadgeIcon(badge))
                    .Append("\"></i></span>")
                    .Append(EscapeHtml(badge))
                    .Append("</span>");
            }
            chipHtml.Append("</span>");
        }

        return "\n\n<blockquote" + identity + " class=\"tool-status " + safePhase + " tool-search-blockquote\" data-search-phase=\"" + safePhase + "\">"
               + "<p class=\"tool-search-title\">网络搜索</p><div class=\"tool-search-chip-wrap\">" + chipHtml + "</div></blockquote>\n\n"
               + "<DSanalysis" + identity + " data-tool-type=\"web_search\" data-analysis-phase=\"" + safePhase + "\"></DSanalysis>\n\n";
    }

    private static IReadOnlyList<SearchChip> SearchChipsFromTool(JsonObject tool, string label)
    {
        var args = ReadString(tool, "arguments_json", "argumentsJson");
        var fromArgs = SearchChipsFromArgs(args);
        return fromArgs.Count > 0 ? fromArgs : SplitSearchChipText(label);
    }

    private static IReadOnlyList<SearchChip> SearchChipsFromArgs(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return [];
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return [];
            if (root.TryGetProperty("queries", out var queries) && queries.ValueKind == JsonValueKind.Array)
            {
                var chips = new List<SearchChip>();
                foreach (var item in queries.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var text = item.GetString();
                        if (!string.IsNullOrWhiteSpace(text)) chips.Add(new SearchChip(text!, []));
                        continue;
                    }
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var query = ReadString(item, "query") ?? ReadString(item, "text") ?? ReadString(item, "q");
                    if (!string.IsNullOrWhiteSpace(query))
                        chips.Add(new SearchChip(query!, SearchBadgesFrom(item)));
                }
                return chips;
            }

            var single = ReadString(root, "query") ?? ReadString(root, "search_query") ?? ReadString(root, "q");
            return string.IsNullOrWhiteSpace(single) ? [] : [new SearchChip(single!, SearchBadgesFrom(root))];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static IReadOnlyList<SearchChip> SplitSearchChipText(string rawText)
    {
        var normalized = Regex.Replace(rawText, "\\s+", " ");
        normalized = Regex.Replace(
            normalized,
            "^\\s*(?:✓\\s*)?(?:网络搜索|联网搜索|搜索完成|网络搜索完成|联网搜索完成)\\s*[:：-]?\\s*",
            string.Empty,
            RegexOptions.IgnoreCase).Trim();
        if (string.IsNullOrWhiteSpace(normalized)) return [];

        var slashParts = Regex.Split(normalized, "\\s*/\\s*")
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();
        if (slashParts.Count > 1)
            return slashParts.Select(ParseSearchChipWithTrailingBadge).ToList();

        var matches = Regex.Matches(normalized, "(.+?)\\s+(news|finance|paper|technology|day|week|month|year)(?=\\s+|$)", RegexOptions.IgnoreCase);
        if (matches.Count > 0)
        {
            return matches
                .Select(m => new SearchChip(m.Groups[1].Value.Trim(), [m.Groups[2].Value.ToLowerInvariant()]))
                .Where(c => c.Text.Length > 0)
                .ToList();
        }

        return [ParseSearchChipWithTrailingBadge(normalized)];
    }

    private static SearchChip ParseSearchChipWithTrailingBadge(string value)
    {
        var match = Regex.Match(value.Trim(), "^(.+?)\\s+(news|finance|paper|technology|day|week|month|year)$", RegexOptions.IgnoreCase);
        return match.Success
            ? new SearchChip(match.Groups[1].Value.Trim(), [match.Groups[2].Value.ToLowerInvariant()])
            : new SearchChip(value.Trim(), []);
    }

    private static IReadOnlyList<string> SearchBadgesFrom(JsonElement obj)
    {
        var badges = new List<string>();
        foreach (var name in new[] { "topic", "time_range", "country" })
        {
            var value = ReadString(obj, name);
            if (string.IsNullOrWhiteSpace(value)) continue;
            badges.Add(name == "country" ? value!.ToUpperInvariant() : value!);
        }
        return badges;
    }

    private static string SearchBadgeIcon(string badge) => badge.ToLowerInvariant() switch
    {
        "news" => "far fa-newspaper",
        "finance" => "fas fa-chart-line",
        "paper" => "fas fa-graduation-cap",
        "technology" => "fas fa-microchip",
        "day" or "week" or "month" or "year" => "far fa-clock",
        _ => badge.Length == 2 && badge.All(char.IsLetter) ? "fas fa-globe-asia" : "fas fa-tag"
    };

    private static string WebToolType(string name) => name switch
    {
        "image-gen" or "image_generation" or "image_generation_and_editing" or "draw_with_canvas" => "image-gen",
        "image-analyze" or "image_analyze" or "analyze_sandbox_image" => "image-analyze",
        "image-action" or "image_action" or "image_file_process" => "image-action",
        "search_web" or "web_search" => "web_search",
        "steel_browser" or "browser" or "web_fetch" => "tool-call",
        "execute_python_code" or "python" => "python",
        "mcp" => "mcp",
        _ => "tool-call"
    };

    private static string ReadableToolLabel(string name, string phase)
    {
        var completed = phase == "completed";
        var error = phase == "error";
        return WebToolType(name) switch
        {
            "image-gen" => completed ? "绘制完成" : error ? "绘制失败" : "正在绘制",
            "image-analyze" => completed ? "图片分析完成" : error ? "图片分析失败" : "正在查看图片",
            "image-action" => completed ? "图片处理完成" : error ? "图片处理失败" : "正在处理图片",
            "python" => completed ? "Python 执行完成" : error ? "Python 执行失败" : "正在执行 Python",
            "mcp" => completed ? "连接器调用完成" : error ? "连接器调用失败" : "正在调用连接器",
            "web_search" or "search_web" => completed ? "联网搜索完成" : error ? "联网搜索失败" : "正在访问互联网",
            _ when name is "web_fetch" or "steel_browser" => completed ? "阅读网页" : error ? "网页阅读失败" : "正在阅读网页",
            _ => completed ? "工具调用完成" : error ? "工具调用失败" : "正在处理..."
        };
    }

    private static string MapWebToolPhase(string? status) => status?.ToLowerInvariant() switch
    {
        "completed" or "complete" or "success" or "succeeded" => "completed",
        "error" or "failed" or "failure" => "error",
        "cancelled" or "canceled" => "cancelled",
        _ => "analyzing"
    };

    private static string? ReadString(JsonObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj[name] is JsonValue value && value.TryGetValue<string>(out var text))
                return text;
        }
        return null;
    }

    private static int? ReadInt(JsonObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj[name] is JsonValue value && value.TryGetValue<int>(out var number))
                return number;
        }
        return null;
    }

    private static double? ReadDouble(JsonObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj[name] is JsonValue value && value.TryGetValue<double>(out var number))
                return number;
        }
        return null;
    }

    private static string? ReadString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        return value.GetString();
    }

    private static string EscapeHtml(string value) =>
        System.Net.WebUtility.HtmlEncode(value);

    private sealed record CloudTimelineItem(int ContentOffset, int TimelineIndex, int Order, string Markup);

    private sealed record SearchChip(string Text, IReadOnlyList<string> Badges);

    private static LocalTimelineParse ParseWebTimelineForLocal(string source)
    {
        var visible = new StringBuilder();
        var thinkingSegments = new JsonArray();
        var toolCalls = new JsonArray();
        var thinking = new StringBuilder();
        var timeline = 0;
        var hasTimeline = false;

        void AppendVisible(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var clean = ChatMessageText.RemoveSystemHints(text);
            visible.Append(clean);
        }

        void AppendThinking(string text)
        {
            var clean = text.Trim();
            if (string.IsNullOrWhiteSpace(clean)) return;
            var offset = visible.Length;
            thinkingSegments.Add(new JsonObject
            {
                ["source"] = clean,
                ["content_offset"] = offset,
                ["timeline_index"] = timeline++,
                ["elapsed_seconds"] = 0
            });
            if (thinking.Length > 0) thinking.Append("\n\n");
            thinking.Append(clean);
            hasTimeline = true;
        }

        void AppendThinkingWithEmbeddedTools(string text)
        {
            var literals = MarkdownSource.LiteralSpans(text);
            var posInThinking = 0;
            while (posInThinking < text.Length)
            {
                var nextTool = FindNextWebToolMarker(text, posInThinking, literals);
                if (nextTool < 0)
                {
                    AppendThinking(text[posInThinking..]);
                    break;
                }

                if (nextTool > posInThinking)
                    AppendThinking(text[posInThinking..nextTool]);

                var end = FindWebTimelineMarkerEnd(text, nextTool);
                if (end < 0)
                {
                    AppendThinking(text[nextTool..]);
                    break;
                }

                if (UnclosedBareDsTagLength(text[nextTool..end]) is > 0 and var tagLength)
                {
                    posInThinking = nextTool + tagLength;
                    continue;
                }

                AppendTool(text[nextTool..end]);
                posInThinking = end;
            }
        }

        void AppendTool(string unit)
        {
            if (unit.Contains("data-tool-call=", StringComparison.OrdinalIgnoreCase))
            {
                AppendVisible(unit);
                return;
            }
            var tool = ParseWebToolUnitForLocal(unit, visible.Length, timeline);
            if (tool is null) return;
            toolCalls.Add(tool);
            timeline++;
            hasTimeline = true;
        }

        void ParseVisible(string source)
        {
            var pos = 0;
            var literals = MarkdownSource.LiteralSpans(source);
            while (pos < source.Length)
            {
                var next = FindNextWebToolMarker(source, pos, literals);
                if (next < 0)
                {
                    AppendVisible(source[pos..]);
                    break;
                }

                if (next > pos)
                    AppendVisible(source[pos..next]);

                var end = FindWebTimelineMarkerEnd(source, next);
                if (end < 0)
                {
                    AppendVisible(source.Substring(next, 1));
                    pos = next + 1;
                    continue;
                }

                var unit = source[next..end];
                if (UnclosedBareDsTagLength(unit) is > 0 and var tagLength)
                {
                    pos = next + tagLength;
                    continue;
                }

                if (StartsWithToolStatusBlockquote(source, next))
                {
                    var afterStatus = SkipWhitespace(source, end);
                    if (StartsWithIgnoreCase(source, afterStatus, "<DSanalysis"))
                    {
                        var dsEnd = FindWebTimelineMarkerEnd(source, afterStatus);
                        if (dsEnd > afterStatus)
                        {
                            var dsUnit = source[afterStatus..dsEnd];
                            if (ShouldKeepDsAnalysisInVisibleContent(dsUnit))
                            {
                                AppendVisible(source[next..dsEnd]);
                                pos = dsEnd;
                                continue;
                            }
                        }
                    }
                }

                if (unit.Contains("data-tool-call=", StringComparison.OrdinalIgnoreCase)
                    || unit.Contains("tool-subagent-blockquote", StringComparison.OrdinalIgnoreCase)
                    || ShouldKeepDsAnalysisInVisibleContent(unit))
                    AppendVisible(unit);
                else
                    AppendTool(unit);
                pos = end;
            }
        }

        var splitter = new InlineThinkSplitter();
        splitter.Feed(source, part =>
        {
            if (part.Thinking.Length > 0) AppendThinkingWithEmbeddedTools(part.Thinking);
            if (part.Visible.Length > 0) ParseVisible(part.Visible);
        });
        var tail = splitter.Flush();
        if (tail.Thinking.Length > 0) AppendThinkingWithEmbeddedTools(tail.Thinking);
        if (tail.Visible.Length > 0) ParseVisible(tail.Visible);

        return new LocalTimelineParse(
            visible.ToString(),
            thinking.Length == 0 ? null : thinking.ToString(),
            toolCalls,
            thinkingSegments,
            hasTimeline);
    }

    private static int SkipWhitespace(string source, int start)
    {
        var pos = Math.Clamp(start, 0, source.Length);
        while (pos < source.Length && char.IsWhiteSpace(source[pos]))
            pos++;
        return pos;
    }

    private static bool ShouldKeepDsAnalysisInVisibleContent(string unit)
    {
        return DsDataToolType(unit) is "python" or "mcp" or "image-action" or "code-search";
    }

    private static string? DsDataToolType(string unit)
    {
        if (!StartsWithIgnoreCase(unit, 0, "<DSanalysis")) return null;
        var openEnd = unit.IndexOf('>');
        if (openEnd < 0) return null;

        var match = Regex.Match(
            unit[..openEnd],
            "\\bdata-tool-type\\s*=\\s*([\"'])(?<type>[^\"']+)\\1",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["type"].Value.Trim().ToLowerInvariant() : null;
    }

    /// <summary>
    /// The server closes every typeless <c>&lt;DSanalysis&gt;</c> it writes, and those hold
    /// tool summaries that stay hidden. One without its own closing tag is answer text that
    /// merely contains the tag, so only the tag is skipped. Returns its length, or 0.
    /// </summary>
    private static int UnclosedBareDsTagLength(string unit)
    {
        const string open = "<DSanalysis";
        if (!StartsWithIgnoreCase(unit, 0, open) || DsDataToolType(unit) is not null) return 0;
        var openEnd = unit.IndexOf('>');
        if (openEnd < 0 || unit[..openEnd].Contains("data-tool-call=", StringComparison.OrdinalIgnoreCase)) return 0;
        var closed = unit.EndsWith("</DSanalysis>", StringComparison.OrdinalIgnoreCase)
            && IndexOfIgnoreCase(unit, open, openEnd) < 0;
        return closed ? 0 : openEnd + 1;
    }

    private static JsonObject? ParseWebToolUnitForLocal(string unit, int contentOffset, int timelineIndex)
    {
        if (string.IsNullOrWhiteSpace(unit)) return null;
        var isDs = StartsWithIgnoreCase(unit, 0, "<DSanalysis");
        var body = isDs ? StripTagPair(unit, "DSanalysis").Trim() : string.Empty;
        if (isDs && (string.IsNullOrWhiteSpace(body) || DsDataToolType(unit) is null)) return null;

        var parsed = MolaGptMarkupSplitter.Split(unit).FirstOrDefault(item => item.Kind != MarkupUnitKind.Markdown);
        if (parsed is null) return null;
        var name = MolaGptMarkupSplitter.ToolName(parsed);
        var phase = MolaGptMarkupSplitter.ToolPhase(parsed, isFinal: true);
        var label = isDs
            ? ReadableToolLabel(name, phase)
            : ExtractSteelStepTitle(unit) ?? HtmlToText(unit);
        if (string.IsNullOrWhiteSpace(label))
            label = ReadableToolLabel(name, phase);

        var obj = new JsonObject
        {
            ["id"] = "cloud-tool-" + timelineIndex,
            ["name"] = name,
            ["status"] = phase == "error" ? "error" : phase == "cancelled" ? "cancelled" : phase == "completed" ? "completed" : "running",
            ["label"] = label,
            ["content_offset"] = contentOffset,
            ["timeline_index"] = timelineIndex,
            ["provider"] = "MolaGPT"
        };
        if (name == "search_web")
        {
            var chips = ExtractSearchChips(unit);
            obj["label"] = "网络搜索";
            obj["summary"] = string.Join(" / ", chips.Select(c => c.Text)).Trim();
            obj["arguments_json"] = BuildSearchArgumentsJson(chips);
        }
        else if (name == "web_fetch" && !string.IsNullOrWhiteSpace(body))
            ApplyWebFetchResult(obj, body);
        else if (!string.IsNullOrWhiteSpace(body))
            obj["detail"] = body;
        else if (StartsWithIgnoreCase(unit, 0, "<steel-step"))
        {
            var preview = ExtractSteelStepPreview(unit);
            if (!string.IsNullOrWhiteSpace(preview))
                obj["detail"] = preview;
            if (name is "web_fetch" or "steel_browser")
                obj["provider"] = "Steel Browser";
        }
        return obj;
    }

    private static void ApplyWebFetchResult(JsonObject tool, string body)
    {
        tool["provider"] = "Steel Browser";
        tool["result_preview_json"] = body;

        var existingDetail = ReadString(tool, "detail");
        if (!string.IsNullOrWhiteSpace(existingDetail)) return;

        var summary = ExtractDsField(body, "URL")
            ?? ExtractDsField(body, "页面标题")
            ?? ExtractMarkdownLinkTarget(body);
        if (!string.IsNullOrWhiteSpace(summary))
            tool["detail"] = TruncateSingleLine(summary!, 180);
    }

    private static string? ExtractDsField(string body, string fieldName)
    {
        var match = Regex.Match(
            body,
            @"(?im)^\s*-\s*(?:\*\*)?" + Regex.Escape(fieldName) + @"(?:\*\*)?\s*[:：]\s*(.+?)\s*$");
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static string? ExtractMarkdownLinkTarget(string body)
    {
        var match = Regex.Match(body, @"\[[^\]]+\]\((https?://[^)\s]+)\)", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static string TruncateSingleLine(string value, int maxLength)
    {
        var normalized = Regex.Replace(value.Trim(), @"\s+", " ");
        return normalized.Length <= maxLength ? normalized : normalized[..Math.Max(0, maxLength - 1)] + "…";
    }

    private static string? ExtractSteelStepTitle(string html)
    {
        var match = Regex.Match(
            html,
            "<p\\b[^>]*class=[\"'][^\"']*\\btool-steel-step-title\\b[^\"']*[\"'][^>]*>([\\s\\S]*?)</p>",
            RegexOptions.IgnoreCase);
        return match.Success ? HtmlToText(match.Groups[1].Value) : null;
    }

    private static string? ExtractSteelStepPreview(string html)
    {
        var matches = Regex.Matches(
            html,
            "<span\\b[^>]*class=[\"'][^\"']*\\btool-steel-meta-item\\b[^\"']*[\"'][^>]*>([\\s\\S]*?)</span>",
            RegexOptions.IgnoreCase);
        var items = matches
            .Select(match => HtmlToText(match.Groups[1].Value))
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Distinct()
            .ToArray();
        return items.Length == 0 ? null : string.Join("\n", items);
    }

    private static IReadOnlyList<SearchChip> ExtractSearchChips(string html)
    {
        var chipMatches = Regex.Matches(
            html,
            "<span\\b[^>]*class=[\"'][^\"']*(?<![\\w-])tool-search-chip(?![\\w-])[^\"']*[\"'][^>]*>([\\s\\S]*?)(?=<span\\b[^>]*class=[\"'][^\"']*(?<![\\w-])tool-search-chip(?![\\w-])|</div>|</blockquote>|$)",
            RegexOptions.IgnoreCase);
        var chips = new List<SearchChip>();
        foreach (Match chipMatch in chipMatches)
        {
            var chipHtml = chipMatch.Groups[1].Value;
            var textMatch = Regex.Match(
                chipHtml,
                "<span\\b[^>]*class=[\"'][^\"']*\\btool-search-chip-text\\b[^\"']*[\"'][^>]*>([\\s\\S]*?)</span>",
                RegexOptions.IgnoreCase);
            if (!textMatch.Success) continue;
            var text = HtmlToText(textMatch.Groups[1].Value);
            if (string.IsNullOrWhiteSpace(text)) continue;

            var badges = Regex.Matches(
                    chipHtml,
                    "<span\\b[^>]*class=[\"'][^\"']*\\btool-search-chip-badge\\b[^\"']*[\"'][^>]*>\\s*(?:<span\\b[\\s\\S]*?</span>)?\\s*([^<]+)\\s*</span>",
                    RegexOptions.IgnoreCase)
                .Select(match => HtmlToText(match.Groups[1].Value))
                .Where(badge => !string.IsNullOrWhiteSpace(badge))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            chips.Add(new SearchChip(text, badges));
        }

        if (chips.Count > 0) return chips;

        var textMatches = Regex.Matches(
            html,
            "<span\\b[^>]*class=[\"'][^\"']*\\btool-search-chip-text\\b[^\"']*[\"'][^>]*>([\\s\\S]*?)</span>",
            RegexOptions.IgnoreCase);
        return textMatches
            .Select(match => HtmlToText(match.Groups[1].Value))
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => new SearchChip(text, []))
            .ToArray();
    }

    private static string BuildSearchArgumentsJson(IReadOnlyList<SearchChip> chips)
    {
        var queries = new JsonArray();
        foreach (var chip in chips)
        {
            var query = new JsonObject { ["query"] = chip.Text };
            foreach (var badge in chip.Badges)
            {
                var normalized = badge.Trim();
                if (normalized.Length == 0) continue;
                var lower = normalized.ToLowerInvariant();
                if (lower is "day" or "week" or "month" or "year")
                    query["time_range"] = lower;
                else if (normalized.Length == 2 && normalized.All(char.IsLetter))
                    query["country"] = normalized.ToUpperInvariant();
                else if (!query.ContainsKey("topic"))
                    query["topic"] = lower;
            }
            queries.Add(query);
        }

        return new JsonObject { ["queries"] = queries }.ToJsonString(JsonOptions);
    }

    private static string StripTagPair(string source, string tag)
    {
        var openEnd = source.IndexOf('>');
        if (openEnd < 0) return source;
        var close = IndexOfIgnoreCase(source, "</" + tag + ">", openEnd + 1);
        return close < 0 ? source[(openEnd + 1)..] : source.Substring(openEnd + 1, close - openEnd - 1);
    }

    private static string HtmlToText(string html) =>
        Regex.Replace(html, "<[^>]+>", string.Empty)
            .Replace("&nbsp;", " ")
            .Replace("&amp;", "&")
            .Replace("&lt;", "<")
            .Replace("&gt;", ">")
            .Replace("&quot;", "\"")
            .Replace("&#39;", "'")
            .Trim();

    private static int FindNextWebToolMarker(string source, int start, IReadOnlyList<Markdig.Syntax.SourceSpan> literals)
    {
        while (start < source.Length)
        {
            var next = MinPositive(
                IndexOfIgnoreCase(source, "<steel-step", start),
                IndexOfIgnoreCase(source, "<DSanalysis", start),
                IndexOfNextToolStatusBlockquote(source, start));
            if (next < 0) return -1;
            var literalEnd = literals.Where(span => span.Start <= next && next <= span.End)
                .Select(span => span.End).DefaultIfEmpty(-1).First();
            if (literalEnd < 0) return next;
            start = literalEnd + 1;
        }
        return -1;
    }

    private static int FindWebTimelineMarkerEnd(string source, int start)
    {
        if (StartsWithIgnoreCase(source, start, "<steel-step")) return FindTagEnd(source, start, "</steel-step>");
        if (StartsWithIgnoreCase(source, start, "<DSanalysis")) return FindTagEnd(source, start, "</DSanalysis>");
        if (StartsWithToolStatusBlockquote(source, start)) return FindTagEnd(source, start, "</blockquote>");
        return -1;
    }

    private static int FindTagEnd(string source, int start, string closeTag)
    {
        var close = IndexOfIgnoreCase(source, closeTag, start);
        return close < 0 ? source.Length : close + closeTag.Length;
    }

    private static int IndexOfNextToolStatusBlockquote(string source, int start)
    {
        var pos = IndexOfIgnoreCase(source, "<blockquote", start);
        while (pos >= 0)
        {
            if (StartsWithToolStatusBlockquote(source, pos)) return pos;
            pos = IndexOfIgnoreCase(source, "<blockquote", pos + "<blockquote".Length);
        }
        return -1;
    }

    private static bool StartsWithToolStatusBlockquote(string source, int start)
    {
        if (!StartsWithIgnoreCase(source, start, "<blockquote")) return false;
        var openEnd = source.IndexOf('>', start);
        if (openEnd < 0) return false;
        return source.Substring(start, openEnd - start + 1).Contains("tool-status", StringComparison.OrdinalIgnoreCase);
    }

    private static bool StartsWithIgnoreCase(string source, int start, string value) =>
        start >= 0
        && start + value.Length <= source.Length
        && source.AsSpan(start, value.Length).Equals(value.AsSpan(), StringComparison.OrdinalIgnoreCase);

    private static int IndexOfIgnoreCase(string source, string value, int start = 0) =>
        source.IndexOf(value, start, StringComparison.OrdinalIgnoreCase);

    private static int MinPositive(params int[] values)
    {
        var min = -1;
        foreach (var value in values)
        {
            if (value < 0) continue;
            if (min < 0 || value < min) min = value;
        }
        return min;
    }

    private sealed record LocalTimelineParse(
        string Visible,
        string? Thinking,
        JsonArray ToolCalls,
        JsonArray ThinkingSegments,
        bool HasTimeline);

    private static ConversationRow ToLocalConversation(string id, JsonObject metadata, ConversationRow? existing)
    {
        var created = ParseCloudTimestamp(metadata["time"]) is var time && time > 0
            ? time
            : existing?.CreatedAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var updated = ParseCloudTimestamp(metadata["updated_at"] ?? metadata["time"]);
        if (updated <= 0) updated = created;

        return new ConversationRow(
            Id: id,
            Title: metadata["title"]?.GetValue<string>() ?? existing?.Title ?? "新对话",
            ModelId: metadata["model"]?.GetValue<string>() ?? existing?.ModelId,
            ProviderId: existing?.ProviderId ?? MolaGptProviderIds.Proxy,
            CreatedAt: created,
            UpdatedAt: updated,
            Pinned: metadata["pinned"]?.GetValue<bool>() ?? existing?.Pinned ?? false,
            DeletedAt: null);
    }

    private static bool IsCloudSyncable(ConversationRow row) =>
        // Chat (molagpt-proxy) always syncs. Work (molagpt-local-tools) is gated
        // behind WorkCloudSyncEnabled — currently false, so Work conversations
        // stay local and no sync UI is exposed for them.
        string.Equals(row.ProviderId, MolaGptProviderIds.Proxy, StringComparison.OrdinalIgnoreCase)
        || (WorkCloudSyncEnabled
            && string.Equals(row.ProviderId, MolaGptProviderIds.LocalTools, StringComparison.OrdinalIgnoreCase));

    private async Task<(IReadOnlyList<ConversationRow> Confirmed, IReadOnlySet<string> Superseded, int Missing)> ConfirmUploadsAsync(
        string jwt, IReadOnlyList<ConversationUpload> uploads, JsonArray serverList, JsonObject? syncResults,
        string syncTimestamp, long generation, CancellationToken ct)
    {
        var confirmed = new List<ConversationRow>();
        var superseded = new HashSet<string>(StringComparer.Ordinal);
        if (uploads.Count == 0) return (confirmed, superseded, 0);
        var returned = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var metadata in serverList.OfType<JsonObject>())
        {
            if (metadata["id"]?.GetValue<string>() is { } id)
                returned[id] = metadata;
        }

        var missing = 0;
        foreach (var upload in uploads)
        {
            ct.ThrowIfCancellationRequested();
            ThrowIfAccountGenerationChanged(generation);
            var version = upload.Version;
            var id = version.Row.Id;
            if (_conversations.GetCloudRevision(id) != version.Revision) continue;
            var metadata = returned.GetValueOrDefault(id);

            if (syncResults?[id] is JsonObject itemResult && itemResult["status"]?.GetValue<string>() is { } itemStatus)
            {
                var itemRev = itemResult["content_rev"]?.GetValue<string>();
                if (itemStatus is "ok" or "unchanged_same_body")
                {
                    var metaToSave = metadata ?? (upload.Metadata.DeepClone() as JsonObject ?? new JsonObject());
                    if (!string.IsNullOrWhiteSpace(itemRev)) metaToSave["content_rev"] = itemRev;
                    var settings = CloudMetadataChanges(id, metaToSave, syncTimestamp, upload.Messages.Count > 0 ? itemRev : null);
                    var acceptedRow = upload.UpdatedRow;
                    if (upload.Messages.Count == 0 && metadata is not null)
                    {
                        // A metadata acknowledgement does not mean the local message body is current.
                        var serverRev = metadata["content_rev"]?.GetValue<string>();
                        if (serverRev is not null && serverRev != _settings.Get(ContentRevKey(id)))
                            settings[DetailRefreshKey(id)] = syncTimestamp;
                        if (version.Changes == CloudChanges.Thinking)
                            acceptedRow = ToLocalConversation(id, metadata, version.Row);
                    }
                    if (ApplyCloudSnapshot(generation, id, version.Revision, acceptedRow, null, settings, ct, CloudChanges.None))
                        confirmed.Add(acceptedRow ?? upload.Row);
                    continue;
                }
                if (itemStatus == "deleted")
                {
                    ApplyCloudSnapshot(generation, id, version.Revision,
                        version.Row with { DeletedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                        null, DeletedConversationChanges(id), ct, CloudChanges.None);
                    continue;
                }
                if (itemStatus == "conflict")
                {
                    if (upload.Messages.Count == 0 && metadata?["content_rev"] is JsonValue latestRev)
                    {
                        // Rebase only the metadata precondition. Keep the body revision and pending edits intact.
                        var local = upload.Metadata.DeepClone().AsObject();
                        local["content_rev"] = latestRev.DeepClone();
                        KeepNewerThinking(local, metadata["thinking"] as JsonObject);
                        ApplyCloudSnapshot(generation, id, version.Revision, null, null,
                            new Dictionary<string, string?> { [CloudMetadataKey(id)] = local.ToJsonString(JsonOptions) }, ct);
                        missing++;
                        continue;
                    }
                    var detail = await FetchConversationAsync(jwt, id, ct).ConfigureAwait(false);
                    var remoteMeta = detail?["metadata"] as JsonObject;
                    var remoteBody = detail?["messages"] as JsonArray;
                    var remoteRev = detail?["content_rev"]?.GetValue<string>()
                        ?? remoteMeta?["content_rev"]?.GetValue<string>();
                    if (remoteMeta is not null && remoteBody is not null && !string.IsNullOrEmpty(remoteRev)
                        && IsSettledSameRuns(upload.Messages, remoteBody))
                    {
                        var incoming = ToLocalMessages(id, remoteBody).ToArray();
                        var resolvedRow = ToLocalConversation(id, remoteMeta, upload.Row);
                        if (ApplyCloudSnapshot(generation, id, version.Revision, resolvedRow, incoming,
                                CloudMetadataChanges(id, remoteMeta, syncTimestamp, remoteRev), ct, CloudChanges.None))
                        {
                            confirmed.Add(resolvedRow);
                            continue;
                        }
                    }
                    missing++;
                    continue;
                }
                missing++;
                continue;
            }

            DiagnosticLog.Write("sync", $"missing sync_results entry conv={id}");
            missing++;
        }

        return (confirmed, superseded, missing);
    }

    /// <summary>
    /// True when remote already holds the settled terminal copy of the exact same turns/stream_runs
    /// so batch sync can adopt the server's canonical snapshot and content_rev without duplicating or losing work.
    /// </summary>
    private static bool IsSettledSameRuns(JsonArray local, JsonArray remote)
    {
        if (local.Count != remote.Count || local.Count == 0) return false;
        var hasRun = false;
        for (var i = 0; i < local.Count; i++)
        {
            if (local[i] is not JsonObject a || remote[i] is not JsonObject b) return false;
            var role = a["role"]?.GetValue<string>();
            if (!string.Equals(role, b["role"]?.GetValue<string>(), StringComparison.Ordinal)) return false;
            if (role == "assistant")
            {
                var localRunId = GetCloudRunId(a);
                var remoteRunId = GetCloudRunId(b);
                if (!string.IsNullOrWhiteSpace(localRunId) || !string.IsNullOrWhiteSpace(remoteRunId))
                {
                    if (!string.Equals(localRunId, remoteRunId, StringComparison.Ordinal)
                        || !IsTerminalRun(GetCloudRunStatus(b)))
                        return false;
                    hasRun = true;
                    continue;
                }
            }
            if (!JsonNode.DeepEquals(a["content"], b["content"])) return false;
        }
        return hasRun;
    }

    private sealed record ConversationUpload(
        CloudConversationVersion Version, ConversationRow Row, JsonObject Metadata, JsonArray Messages, string? BaseContentRev = null)
    {
        public bool AlreadySubmitted => Version.Changes.HasFlag(CloudChanges.AwaitingConfirmation);
        public ConversationRow? UpdatedRow => Row == Version.Row ? null : Row;
        public JsonObject ToPayload()
        {
            var payload = new JsonObject { ["metadata"] = Metadata.DeepClone(), ["messages"] = Messages.DeepClone() };
            if (Messages.Count == 0 && Version.Changes == CloudChanges.Thinking) payload["thinking_only"] = true;
            else if (BaseContentRev is not null) payload["base_content_rev"] = BaseContentRev;
            return payload;
        }
    }

    private static Dictionary<string, string?> DeletedConversationChanges(string id) => new()
    {
        [ConversationSyncKey(id)] = null,
        [CloudMetadataKey(id)] = null,
        [ContentRevKey(id)] = null,
        [DetailRefreshKey(id)] = null,
        [DetailParserVersionKey(id)] = null,
        [TitleGeneratedKey(id)] = null
    };

    private Dictionary<string, string?> CloudMetadataChanges(string id, JsonObject metadata, string syncTimestamp, string? contentRev = null)
    {
        KeepNewerThinking(metadata, GetThinking(id));
        var dict = new Dictionary<string, string?>
        {
            [ConversationSyncKey(id)] = syncTimestamp,
            [CloudMetadataKey(id)] = metadata.ToJsonString(JsonOptions)
        };
        if (!string.IsNullOrWhiteSpace(contentRev))
            dict[ContentRevKey(id)] = contentRev;
        return dict;
    }

    private static string ContentRevKey(string conversationId) => ConversationContentRevPrefix + conversationId;

    private static void KeepNewerThinking(JsonObject metadata, JsonObject? candidate)
    {
        if (candidate is not null && (candidate["updated_at"]?.GetValue<long>() ?? 0) >
            (metadata["thinking"]?["updated_at"]?.GetValue<long>() ?? 0))
            metadata["thinking"] = candidate.DeepClone();
    }

    public JsonObject? GetThinking(string id) => LoadCloudMetadata(id)?["thinking"] as JsonObject;

    public void SaveThinking(string id, JsonObject preference)
    {
        var metadata = LoadCloudMetadata(id) ?? new JsonObject();
        var stamp = preference["updated_at"]!.GetValue<long>();
        if (stamp <= (metadata["thinking"]?["updated_at"]?.GetValue<long>() ?? 0)) return;
        metadata["thinking"] = preference.DeepClone();
        _conversations.SaveThinkingMetadata(id, CloudMetadataKey(id), metadata.ToJsonString(JsonOptions));
        _ = SyncThinkingAsync(Interlocked.Increment(ref _thinkingChange), _auth.SessionGeneration);
    }

    private int _thinkingChange;

    private async Task SyncThinkingAsync(int change, long generation)
    {
        await Task.Delay(1000).ConfigureAwait(false);
        if (change != Volatile.Read(ref _thinkingChange) || generation != _auth.SessionGeneration) return;
        await _syncGate.WaitAsync().ConfigureAwait(false);
        _syncGate.Release();
        if (change == Volatile.Read(ref _thinkingChange) && generation == _auth.SessionGeneration)
            await TryPeriodicSyncAsync(CancellationToken.None, publishStatus: false, userInitiated: false).ConfigureAwait(false);
    }

    private JsonObject? LoadCloudMetadata(string conversationId)
    {
        var raw = _settings.Get(CloudMetadataKey(conversationId));
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonNode.Parse(raw) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static string ConversationSyncKey(string conversationId) => ConversationSyncPrefix + conversationId;

    private static string CloudMetadataKey(string conversationId) => ConversationMetadataPrefix + conversationId;

    private static IEnumerable<MessageRow> ToLocalMessages(string conversationId, JsonArray messages)
    {
        var lastCreatedAt = long.MinValue;
        foreach (var node in messages)
        {
            if (node is not JsonObject msg) continue;
            var role = msg["role"]?.GetValue<string>() ?? "assistant";
            var content = ExtractContentText(msg["content"]);
            var timeline = role == "assistant"
                ? ParseWebTimelineForLocal(content)
                : new LocalTimelineParse(content, null, new JsonArray(), new JsonArray(), false);
            var splitThinking = timeline.HasTimeline
                ? new InlineThinkingParts(timeline.Visible, timeline.Thinking)
                : ChatMessageText.SplitInlineThinking(content);
            content = splitThinking.Visible;
            if (string.IsNullOrWhiteSpace(content) && role != "assistant") continue;

            var createdAt = ParseMessageTimestamp(msg["timestamp"]);
            if (createdAt <= lastCreatedAt)
                createdAt = lastCreatedAt + 1;
            lastCreatedAt = createdAt;
            var meta = new JsonObject();
            var messageMeta = msg["meta"] as JsonObject;
            if (msg["model"] is JsonNode model) meta["model"] = model.DeepClone();
            if (msg["model_label"] is JsonNode modelLabel) meta["model"] = modelLabel.DeepClone();
            if (messageMeta is not null)
            {
                foreach (var kv in messageMeta)
                    if (kv.Value is JsonNode metaNode)
                        meta[kv.Key] = metaNode.DeepClone();
            }
            if (msg["content"] is JsonArray rawContent)
                meta["content_parts"] = rawContent.DeepClone();
            if (!meta.ContainsKey("sources") && msg["sources"] is JsonNode directSources)
                meta["sources"] = directSources.DeepClone();
            if (timeline.ToolCalls.Count > 0)
                meta["tool_calls"] = timeline.ToolCalls.DeepClone();
            if (timeline.ThinkingSegments.Count > 0)
                meta["thinking_segments"] = CloneLocalThinkingSegmentsWithExistingTiming(timeline.ThinkingSegments, messageMeta);
            string? thinkingText = null;
            if (msg["reasoning_content"] is JsonNode thinking)
            {
                try { thinkingText = thinking.GetValue<string>(); }
                catch (InvalidOperationException) { }
            }
            if (!string.IsNullOrWhiteSpace(splitThinking.Thinking))
                thinkingText = MergeThinking(thinkingText, splitThinking.Thinking);
            if (!string.IsNullOrWhiteSpace(thinkingText))
            {
                meta["thinking"] = thinkingText.Trim();
            }

            yield return new MessageRow(
                Id: Guid.NewGuid().ToString("N"),
                ConversationId: conversationId,
                Role: role,
                Content: content,
                Meta: meta.Count == 0 ? null : meta.ToJsonString(JsonOptions),
                CreatedAt: createdAt);
        }
    }

    private static JsonArray CloneLocalThinkingSegmentsWithExistingTiming(JsonArray parsedSegments, JsonObject? messageMeta)
    {
        var clone = parsedSegments.DeepClone() as JsonArray ?? new JsonArray();
        if (messageMeta?["thinking_segments"] is not JsonArray existingSegments)
            return clone;

        var elapsedBySource = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var node in existingSegments)
        {
            if (node is not JsonObject item) continue;
            var source = ReadString(item, "source");
            var elapsed = ReadDouble(item, "elapsed_seconds", "elapsedSeconds");
            if (!string.IsNullOrWhiteSpace(source) && elapsed is > 0)
                elapsedBySource[source] = elapsed.Value;
        }

        foreach (var node in clone)
        {
            if (node is not JsonObject item) continue;
            var source = ReadString(item, "source");
            if (!string.IsNullOrWhiteSpace(source) && elapsedBySource.TryGetValue(source, out var elapsed))
                item["elapsed_seconds"] = elapsed;
        }

        return clone;
    }

    private static string? MergeThinking(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(second)) return first;
        if (string.IsNullOrWhiteSpace(first)) return second;
        if (first.Contains(second, StringComparison.Ordinal)) return first;
        if (second.Contains(first, StringComparison.Ordinal)) return second;
        return first.TrimEnd() + "\n\n" + second.TrimStart();
    }

    private static string ExtractContentText(JsonNode? content)
    {
        if (content is null) return string.Empty;
        if (content is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        if (content is not JsonArray array) return content.ToJsonString(JsonOptions);

        var parts = new List<string>();
        foreach (var item in array.OfType<JsonObject>())
        {
            var type = item["type"]?.GetValue<string>();
            if (type == "text" && item["text"]?.GetValue<string>() is { } textPart)
                parts.Add(textPart);
            else if (type == "image_url")
                parts.Add("[图片]");
        }

        return string.Join("\n", parts);
    }

    private static long ParseMessageTimestamp(JsonNode? node)
    {
        if (node is null) return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var longValue))
                return longValue > 9_999_999_999 ? longValue : longValue * 1000;
            if (value.TryGetValue<double>(out var doubleValue))
            {
                var number = (long)doubleValue;
                return number > 9_999_999_999 ? number : number * 1000;
            }
            if (value.TryGetValue<string>(out var text))
                return ToUnixMilliseconds(text);
        }

        return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    private static long ParseCloudTimestamp(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return ToUnixMilliseconds(text);
        return 0;
    }

    private static long ToUnixMilliseconds(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return 0;
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
            ? dto.ToUnixTimeMilliseconds()
            : 0;
    }

    private static string ToIso(long unixMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private void PublishStatus(long generation, CloudSyncState state, string message, bool userInitiated = false)
    {
        if (generation != _auth.SessionGeneration) return;
        StatusChanged?.Invoke(this, new CloudSyncStatusChangedEventArgs(
            state, message, DateTimeOffset.Now, generation, userInitiated));
    }
}

public sealed record CloudPushOutcome(bool Succeeded, string Status, string? ContentRev);

public sealed record CloudSyncResult(
    int Uploaded,
    int Downloaded,
    int Deleted,
    string LastSyncTimestamp,
    IReadOnlyList<ConversationRow> ChangedRows,
    IReadOnlyList<string> RemovedIds,
    bool RequiresFullReload);

public sealed record CloudMetadataMergeResult(
    int Upserted,
    int RemoteDeleted,
    IReadOnlyList<ConversationRow> ChangedRows,
    IReadOnlyList<string> RemovedIds,
    bool FullyMerged);

internal readonly record struct AccountBindingResult(
    int PurgedConversationCount,
    IReadOnlyList<string> PurgedIds)
{
    public static AccountBindingResult Empty { get; } = new(0, Array.Empty<string>());
}

public enum CloudSyncState
{
    Idle,
    Syncing,
    Success,
    Error,
    Disabled
}

public sealed record CloudSyncStatusChangedEventArgs(
    CloudSyncState State,
    string Message,
    DateTimeOffset Timestamp,
    long SessionGeneration,
    bool IsUserInitiated = false);
