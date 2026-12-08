using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace MolaGPT.Desktop.Services;

public enum SlidesSyncState { Loading, Saved, Pending, Saving, Offline, Failed, ReadOnly }

/// <summary>Content replaced by something other than a local edit: a cloud version, or local edits merged onto one.</summary>
public sealed record SlidesReplacement(IReadOnlyList<string> ChangedSlides, bool Merged, bool SaveReconciled = false);

/// <summary>
/// One presentation on this device: the cloud version the working copy is based on, the working copy,
/// and the save loop between them. Unsaved edits stay on disk until the cloud accepts them. When the cloud
/// has moved on (the model, the web editor or another device saved), local edits are replayed onto the
/// latest version with the web editor's three-way merge and saved again, so neither side is lost.
/// </summary>
public sealed class SlidesDocument
{
    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(1.2);
    private static readonly TimeSpan PersistDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(2)];

    private readonly SlidesEditorService _service;
    private readonly LocalSlideDraft _draft;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource? _saveTimer, _persistTimer;
    private int _failures;

    public SlidesDocument(SlidesEditorService service, string id, string? conversation, string? draftRoot = null)
    {
        _service = service;
        Id = id;
        Account = service.Account ?? throw new InvalidOperationException("请先登录 MolaGPT");
        _draft = new LocalSlideDraft(draftRoot ?? DraftRoot, Account, id) { Conversation = conversation };
    }

    public static string DraftRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MolaGPT", "presentations");

    public static LocalSlideDraft DraftFor(SlidesEditorService service, string id) =>
        new(DraftRoot, service.Account ?? throw new InvalidOperationException("请先登录 MolaGPT"), id);

    public string Id { get; }
    public string Account { get; }
    public LocalSlideDraft Draft => _draft;
    public JsonObject Deck => _draft.Deck;
    public int Revision => _draft.Revision;
    public bool Loaded => _draft.Revision > 0;
    public bool CanEdit => _draft.CanEdit;
    public bool Dirty => _draft.Dirty;
    public string? Conversation => _draft.Conversation;
    public bool ConversationDeleted => _draft.ConversationDeleted;
    public SlidesSyncState State { get; private set; } = SlidesSyncState.Loading;
    public string? Problem { get; private set; }

    /// <summary>Set while the model edits this presentation; local saves wait until it is cleared.</summary>
    public bool Locked { get; set; }

    public event Action? StateChanged;
    public event Action<SlidesReplacement>? Replaced;

    /// <summary>Shows the local copy at once, then brings it up to date with the cloud.</summary>
    public async Task OpenAsync()
    {
        if (_draft.Read())
        {
            Replaced?.Invoke(new(_draft.Deck["slides"]!.AsArray().Select(LocalSlideDraft.Id).ToArray(), false));
            UpdateState();
        }
        await SyncAsync();
    }

    private async Task SyncAsync(CancellationToken schedule = default)
    {
        await PullAsync();
        if (Dirty) await SaveAsync(schedule);
    }

    /// <summary>Fetches the cloud version when it may be newer than <paramref name="atLeast"/>.</summary>
    public async Task PullAsync(int? atLeast = null)
    {
        try
        {
            await _gate.WaitAsync(_life.Token);
        }
        catch (OperationCanceledException) { return; }
        try
        {
            if (atLeast is { } revision && revision <= _draft.Revision) return;
            await PullCoreAsync();
            Problem = null;
            UpdateState();
        }
        catch (Exception ex) when (Handle("pull", ex)) { }
        finally { _gate.Release(); }
    }

    /// <summary>Call after every change to <see cref="Deck"/> (or after <see cref="Replace"/>).</summary>
    public void Changed()
    {
        if (!Loaded) return;
        PruneAssets();
        Debounce(ref _persistTimer, PersistDelay, _ => { Persist(); return Task.CompletedTask; });
        Debounce(ref _saveTimer, SaveDelay, schedule => SaveAsync(schedule));
        UpdateState();
    }

    /// <summary>Replaces the working copy, for undo, redo and restoring a version.</summary>
    public void Replace(JsonObject deck)
    {
        _draft.SetWorking(deck);
        Changed();
    }

    /// <summary>Drops unsaved local edits and returns to the cloud version they were based on.</summary>
    public void Discard()
    {
        var before = _draft.Deck;
        _draft.SetWorking((JsonObject)_draft.Base.DeepClone());
        Problem = null;
        Persist();
        Replaced?.Invoke(new(ChangedSlides(before, _draft.Deck), false));
        UpdateState();
    }

    /// <summary>Saves now and throws unless the cloud holds exactly the working copy.</summary>
    public async Task FlushAsync()
    {
        Cancel(ref _saveTimer);
        if (Dirty && Persist()) Cancel(ref _persistTimer);
        await SaveAsync(flush: true);
        if (!Loaded || Dirty) throw new InvalidOperationException(Problem ?? (!CanEdit ? "当前文稿只读，本机修改已保留" : "本机修改尚未同步"));
    }

    /// <summary>After the caller has persisted the draft, tries a last cloud save.</summary>
    public async Task<bool> CloseAsync()
    {
        Cancel(ref _saveTimer);
        Cancel(ref _persistTimer);
        _life.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            if (Dirty && CanEdit && !Locked) await SaveAsync(flush: true);
            return !Dirty;
        }
        finally
        {
            _life.Cancel();
        }
    }

    public void CancelSync() => _life.Cancel();

    public bool Persist()
    {
        if (!Loaded) return true;
        try
        {
            _draft.Write();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.WriteFailure("slides", $"draft_save presentation={Id} revision={Revision}", ex);
            Problem = "本机草稿保存失败：" + ex.Message;
            SetState(SlidesSyncState.Failed);
            return false;
        }
    }

    private async Task SaveAsync(CancellationToken schedule = default, bool flush = false)
    {
        try
        {
            await _gate.WaitAsync(schedule.CanBeCanceled ? schedule : _life.Token);
        }
        catch (OperationCanceledException) { return; }
        try
        {
            if (schedule.IsCancellationRequested) return;
            for (var attempt = 0; Loaded && Dirty && CanEdit && !Locked; attempt++)
            {
                // Each conflict means someone else saved meanwhile; keep merging, but not forever.
                if (attempt == 4) throw new HttpRequestException("云端版本一直在变化，稍后会重试");
                CheckAccount();
                SetState(SlidesSyncState.Saving);
                var snapshot = (JsonObject)_draft.Deck.DeepClone();
                await UploadAssetsAsync(snapshot);
                var ops = _service.Core.Diff(_draft.Base, snapshot);
                try
                {
                    var saved = ops.Count == 0 ? new SlidesSaveResult(_draft.Revision, null)
                        : await _service.SaveAsync(Id, _draft.Revision, ops, _life.Token);
                    CheckAccount();
                    AdoptRegisteredAssets(snapshot);
                    var canonical = saved.Deck ?? snapshot;
                    var before = _draft.Deck;
                    if (!JsonNode.DeepEquals(canonical, snapshot))
                    {
                        var pending = _service.Core.Diff(snapshot, before);
                        var working = pending.Count == 0 ? (JsonObject)canonical.DeepClone()
                            : _service.Core.Replay(canonical, pending, snapshot);
                        _draft.Accept(canonical, saved.Revision, false);
                        _draft.SetWorking(working);
                        Replaced?.Invoke(new(ChangedSlides(before, working), pending.Count > 0, SaveReconciled: true));
                    }
                    else
                    {
                        _draft.Accept(canonical, saved.Revision, false);
                    }
                    Persist();
                    Publish();
                    if (!flush) break;
                }
                catch (SlidesRevisionConflictException)
                {
                    await PullCoreAsync();
                }
            }
            _failures = 0;
            Problem = null;
            UpdateState();
        }
        catch (Exception ex) when (Handle("sync", ex)) { }
        finally { _gate.Release(); }
    }

    private async Task PullCoreAsync()
    {
        CheckAccount();
        var cloud = await _service.GetAsync(Id, _life.Token);
        CheckAccount();
        var deck = cloud["deck"]!.AsObject();
        var revision = (int)cloud["revision"]!;
        _draft.CanEdit = (bool)cloud["can_edit"]!;
        _draft.Conversation = (string?)cloud["presentation"]?["conversation_id"] ?? _draft.Conversation;
        _draft.ConversationDeleted = (bool?)cloud["presentation"]?["conversation_deleted"] ?? false;
        if (revision != _draft.Revision || !JsonNode.DeepEquals(deck, _draft.Base))
        {
            var before = _draft.Deck;
            var merged = Dirty;
            if (merged)
            {
                var ops = _service.Core.Diff(_draft.Base, _draft.Deck);
                var working = _service.Core.Replay(deck, ops, _draft.Base);
                _draft.Accept(deck, revision, false);
                _draft.SetWorking(working);
            }
            else
            {
                _draft.Accept(deck, revision, true);
            }
            Persist();
            Replaced?.Invoke(new(ChangedSlides(before, _draft.Deck), merged));
        }
        else
        {
            Persist();
        }
        Publish();
    }

    /// <summary>Images added on this device are uploaded before the save that first references them.</summary>
    private async Task UploadAssetsAsync(JsonObject snapshot)
    {
        var known = _draft.Base["assets"]!.AsArray().Select(LocalSlideDraft.Id).ToHashSet();
        var used = LocalSlideDraft.UsedAssets(snapshot["slides"]!);
        var assets = snapshot["assets"]!.AsArray();
        for (var index = assets.Count - 1; index >= 0; index--)
        {
            var asset = assets[index]!;
            var id = LocalSlideDraft.Id(asset);
            if (known.Contains(id)) continue;
            if (!used.Contains(id))
            {
                assets.RemoveAt(index);
                continue;
            }
            var sha = (string)asset["sha256"]!;
            var remote = _draft.Uploaded(sha);
            if (remote is null)
            {
                var bytes = await File.ReadAllBytesAsync(_draft.AssetPath(sha), _life.Token);
                CheckAccount();
                remote = await _service.UploadAsync(Id, bytes, (string)asset["mime"]!, _life.Token);
                CheckAccount();
                if ((string?)remote["sha256"] != sha) throw new IOException("云端图片与本机图片不一致");
                _draft.RememberUpload(sha, remote);
            }
            assets[index] = new JsonObject
            {
                ["id"] = id,
                ["sha256"] = sha,
                ["mime"] = (string)remote["mime"]!,
                ["width"] = (int)remote["width"]!,
                ["height"] = (int)remote["height"]!,
            };
        }
    }

    /// <summary>Edits made while uploading stay in the working copy; only the registered image entries are taken over.</summary>
    private void AdoptRegisteredAssets(JsonObject snapshot)
    {
        var working = _draft.Deck["assets"]!.AsArray();
        foreach (var asset in snapshot["assets"]!.AsArray())
        {
            var existing = working.FirstOrDefault(a => LocalSlideDraft.Id(a) == LocalSlideDraft.Id(asset));
            if (existing is not null && !JsonNode.DeepEquals(existing, asset)
                && (string?)existing["sha256"] == (string?)asset!["sha256"])
                working[working.IndexOf(existing)] = asset!.DeepClone();
        }
    }

    /// <summary>
    /// Keeps the images the pages use, plus every image the base version registered: undo and version
    /// restore may bring back pages that reference them, and the cloud keeps them for its history.
    /// </summary>
    private void PruneAssets()
    {
        var assets = _draft.Deck["assets"]!.AsArray();
        var keep = LocalSlideDraft.UsedAssets(_draft.Deck["slides"]!);
        var present = assets.Select(LocalSlideDraft.Id).ToHashSet();
        foreach (var asset in _draft.Base["assets"]!.AsArray())
        {
            var id = LocalSlideDraft.Id(asset);
            keep.Add(id);
            if (present.Add(id)) assets.Add(asset!.DeepClone());
        }
        for (var i = assets.Count - 1; i >= 0; i--)
            if (!keep.Contains(LocalSlideDraft.Id(assets[i]))) assets.RemoveAt(i);
    }

    /// <summary>Records the failure in <see cref="State"/>; transient ones are retried with backoff.</summary>
    private bool Handle(string operation, Exception ex)
    {
        if (_life.IsCancellationRequested) return true;
        DiagnosticLog.WriteFailure("slides", $"{operation} presentation={Id} revision={Revision}", ex);
        switch (ex)
        {
            case HttpRequestException { StatusCode: HttpStatusCode.Forbidden } forbidden:
                _draft.CanEdit = false;
                Persist();
                Problem = forbidden.Message;
                SetState(SlidesSyncState.ReadOnly);
                return true;
            case HttpRequestException { StatusCode: HttpStatusCode.NotFound }:
                Problem = "该演示文稿已删除，或不属于当前账户";
                SetState(SlidesSyncState.Failed);
                return true;
            case HttpRequestException { StatusCode: null or HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }:
            case OperationCanceledException or TimeoutException:
                Problem = ex is not HttpRequestException { StatusCode: null, InnerException: not null } ? ex.Message
                    : Dirty ? "无法连接 MolaGPT，修改已保存在本机" : "无法连接 MolaGPT";
                SetState(SlidesSyncState.Offline);
                var delay = RetryDelays[Math.Min(_failures++, RetryDelays.Length - 1)];
                Debounce(ref _saveTimer, delay, SyncAsync);
                return true;
            case HttpRequestException or InvalidOperationException or InvalidDataException or IOException:
                Problem = ex.Message;
                SetState(SlidesSyncState.Failed);
                return true;
            default:
                return false;
        }
    }

    private void UpdateState() => SetState(
        !Loaded ? SlidesSyncState.Loading
        : !CanEdit ? SlidesSyncState.ReadOnly
        : Dirty ? SlidesSyncState.Pending
        : SlidesSyncState.Saved);

    private void SetState(SlidesSyncState state)
    {
        State = state;
        StateChanged?.Invoke();
    }

    private void Publish() => _service.PublishSummary(new(
        Id, (string?)_draft.Base["title"], _draft.Base["slides"]?.AsArray().Count, _draft.Revision));

    private void CheckAccount()
    {
        _life.Token.ThrowIfCancellationRequested();
        if (_service.Account != Account) throw new InvalidOperationException("登录账户已更改");
    }

    private void Debounce(ref CancellationTokenSource? timer, TimeSpan delay, Func<CancellationToken, Task> action)
    {
        Cancel(ref timer);
        if (_life.IsCancellationRequested) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        timer = cts;
        _ = RunLater();
        async Task RunLater()
        {
            try { await Task.Delay(delay, cts.Token); }
            catch (OperationCanceledException) { return; }
            await action(cts.Token);
        }
    }

    private static void Cancel(ref CancellationTokenSource? timer)
    {
        timer?.Cancel();
        timer = null;
    }

    private static string[] ChangedSlides(JsonObject before, JsonObject after)
    {
        var old = (before["slides"] as JsonArray ?? []).OfType<JsonObject>().ToDictionary(LocalSlideDraft.Id);
        return (after["slides"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(s => !old.TryGetValue(LocalSlideDraft.Id(s), out var prior) || !JsonNode.DeepEquals(prior, s))
            .Select(LocalSlideDraft.Id).ToArray();
    }
}
