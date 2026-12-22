using System.ComponentModel;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Models;
using MolaGPT.Core.Runtime;
using MolaGPT.Core.Voice;

namespace MolaGPT.ViewModels;

public enum VoicePhase { Idle, Recording, Recognizing, Failed }

public sealed record VoiceNotice(string Text, bool IsError, bool OffersMicrophoneSettings = false);

/// <summary>Recent waveform heights, written from the UI thread and drawn by the view.</summary>
public sealed class VoiceWaveform
{
    private readonly float[] _ring = new float[48];
    private long _count;
    private float _smoothed;

    public event Action? Changed;

    public int Capacity => _ring.Length;

    public void Push(float level)
    {
        _smoothed += (level - _smoothed) * (level >= _smoothed ? 0.72f : 0.42f);
        _ring[_count++ % _ring.Length] = _smoothed;
        Changed?.Invoke();
    }

    public void Clear()
    {
        Array.Clear(_ring);
        _count = 0;
        _smoothed = 0;
        Changed?.Invoke();
    }

    /// <summary>Oldest to newest, padded with zeros on the left.</summary>
    public float this[int index]
    {
        get
        {
            var available = (int)Math.Min(_count, _ring.Length);
            var pad = _ring.Length - available;
            return index < pad ? 0 : _ring[(_count - available + index - pad) % _ring.Length];
        }
    }
}

/// <summary>
/// Click-to-toggle voice input for the composer. One <see cref="Recording"/> per take: late
/// network or audio callbacks can only touch their own run, and the result lands by the
/// three-tier rule (discard / append / fill without sending).
/// </summary>
public sealed partial class VoiceInputViewModel : ObservableObject
{
    private readonly ComposerViewModel _composer;
    private readonly ChatViewModel _chat;
    private readonly SettingsViewModel _settings;
    private readonly VoiceClient _client;
    private readonly IVoiceCapture _capture;
    private readonly IActivityTracker _activity;

    private Recording? _run;
    private OfficialVoiceChannel? _channel;
    private long _channelGeneration;
    private int _failures;
    private bool _visible = true;
    private bool _locked;
    private bool _capturing;
    private bool _suspended;
    private bool _authBlocked;
    private int _retryGeneration;
    private CancellationTokenSource? _detach;
    private (int Start, int End) _pendingSelection;

    public VoiceInputViewModel(ComposerViewModel composer, ChatViewModel chat, SettingsViewModel settings,
        VoiceClient client, IVoiceCapture capture, IActivityTracker activity)
    {
        _composer = composer;
        _chat = chat;
        _settings = settings;
        _client = client;
        _capture = capture;
        _activity = activity;
        composer.PropertyChanged += OnComposerChanged;
        chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChatViewModel.IsConversationLoading)) OnPropertyChanged(nameof(CanStart));
        };
        settings.PropertyChanged += OnSettingsChanged;
        settings.VoiceConfigurationChanged += (_, _) => OnConfigurationChanged();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive), nameof(IsRecording), nameof(IsRecognizing), nameof(IsFailed),
        nameof(CanStart), nameof(CanSendNow), nameof(PanelStatus))]
    private VoicePhase _phase;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PanelStatus))]
    private string _transcript = "";

    [ObservableProperty] private string _timerText = "0:00";
    [ObservableProperty] private string? _remainingText;
    [ObservableProperty] private string? _failureText;

    /// <summary>Muted text after the transcript: 正在听… before any words, 正在识别… after 完成.</summary>
    public string? PanelStatus => Phase switch
    {
        VoicePhase.Recording when Transcript.Length == 0 => "正在听…",
        VoicePhase.Recognizing => Transcript.Length == 0 ? "正在识别…" : " 正在识别…",
        _ => null,
    };
    [ObservableProperty] private bool _isSetupOpen;

    public VoiceWaveform Waveform { get; } = new();

    public bool IsActive => Phase != VoicePhase.Idle;
    public bool IsRecording => Phase == VoicePhase.Recording;
    public bool IsRecognizing => Phase == VoicePhase.Recognizing;
    public bool IsFailed => Phase == VoicePhase.Failed;
    public bool IsMicVisible => !_composer.IsSlidesModeActive
        && !(_composer.IsImageGenerationAvailable && _composer.IsImageGenerationMode);
    public bool CanStart => Phase == VoicePhase.Idle && !_capturing && !_locked && !_suspended && !_chat.IsConversationLoading;

    /// <summary>While a reply streams, every way of ending a take only fills the box.</summary>
    public bool CanSendNow => Phase == VoicePhase.Recording && _run?.Target.Streaming == false
        && !_composer.IsSending && !_composer.IsWaitingForAnswer;

    public string SetupAllowanceText => VoiceText.Allowance(_settings.IsLoggedIn, _settings.AccountStatus?.Voice);
    public bool NeedsLogin => !_settings.IsLoggedIn;
    public bool NeedsSupport => _settings.IsLoggedIn && _settings.AccountStatus?.Voice?.Reason == "not_eligible";
    public bool CanChooseOfficial => _settings.IsLoggedIn && _settings.AccountStatus?.Voice is { } voice
        && voice.Available;
    public bool HasVoiceKey => _settings.HasVoiceKey;
    public bool IsNew => _settings.VoiceIsNew;
    public string OfficialPrivacy => VoiceText.OfficialPrivacy;

    public event Action<VoiceNotice>? NoticeRaised;
    public event Action? SettingsRequested;
    public event Action? LoginRequested;
    public event Action? SupportRequested;

    /// <summary>Asks the view to focus the input box with the caret at this index.</summary>
    public event Action<int>? CaretRequested;

    private bool OfficialEligible => _settings.VoiceRoute == SettingsViewModel.VoiceOfficial
        && _settings.VoiceOfficialConsent && _settings.IsLoggedIn
        && _settings.AccountStatus?.Voice?.Available == true && !_locked;

    private bool Configured => _settings.VoiceRoute == SettingsViewModel.VoiceCustom
        ? _settings.HasVoiceKey
        : _settings.VoiceRoute == SettingsViewModel.VoiceOfficial && OfficialEligible;

    /// <summary>The mic button: starts a take, or offers the service choice when nothing usable is set up.</summary>
    public void Toggle(int selectionStart, int selectionEnd)
    {
        if (!CanStart || !IsMicVisible) return;
        _settings.VoiceSeen = true;
        if (!Configured)
        {
            _pendingSelection = (selectionStart, selectionEnd);
            _ = RefreshStatusAsync();
            RaiseSetupChanged();
            IsSetupOpen = true;
            return;
        }
        Start(selectionStart, selectionEnd);
    }

    [RelayCommand]
    private void OpenAccountAction()
    {
        IsSetupOpen = false;
        if (NeedsLogin) LoginRequested?.Invoke();
        else if (NeedsSupport) SupportRequested?.Invoke();
    }

    [RelayCommand]
    private void AcceptOfficial()
    {
        if (!CanChooseOfficial) return;
        IsSetupOpen = false;
        _settings.VoiceRoute = SettingsViewModel.VoiceOfficial;
        _settings.VoiceOfficialConsent = true;
        if (OfficialEligible) Start(_pendingSelection.Start, _pendingSelection.End);
        else Notify(VoiceText.Allowance(_settings.IsLoggedIn, _settings.AccountStatus?.Voice, withReset: false), true);
    }

    [RelayCommand]
    private void UseCustom()
    {
        IsSetupOpen = false;
        if (!_settings.HasVoiceKey)
        {
            SettingsRequested?.Invoke();
            return;
        }
        _settings.VoiceRoute = SettingsViewModel.VoiceCustom;
        Start(_pendingSelection.Start, _pendingSelection.End);
    }

    private void Start(int selectionStart, int selectionEnd)
    {
        if (!CanStart || !IsMicVisible) return;
        VoiceAccess? access;
        if (_settings.VoiceRoute == SettingsViewModel.VoiceCustom)
        {
            access = _settings.LoadVoiceKey() is { Length: > 0 } key ? new CustomVoiceAccess(key) : null;
        }
        else
        {
            _failures = 0;
            _authBlocked = false;
            access = EnsureChannel();
        }
        if (access is null) return;

        var text = _composer.Text ?? "";
        var start = Math.Clamp(Math.Min(selectionStart, selectionEnd), 0, text.Length);
        var end = Math.Clamp(Math.Max(selectionStart, selectionEnd), 0, text.Length);
        var target = new VoiceTarget(_settings.AccountSessionGeneration, _chat.NavigationToken, text, start, end,
            _chat.ActiveProvider?.Id, _chat.ActiveModel?.Id, _composer.Quote,
            _composer.Attachments.ToArray(), _composer.ArtifactReferences.ToArray(), _composer.IsSending);
        Recording? run = null;
        run = new Recording(target, access, new VoiceCaptureControl((elapsed, level) =>
            _chat.PostToUi(() => { if (_run == run && run is not null) Meter(run, elapsed, level); })));
        _detach?.Cancel();
        _run = run;
        Transcript = "";
        FailureText = null;
        TimerText = "0:00";
        RemainingText = null;
        Waveform.Clear();
        Phase = VoicePhase.Recording;
        run.NavigationWatch = target.Navigation.Register(() => _chat.PostToUi(() => { if (_run == run) Cancel(); }));
        _ = RunAsync(run);
    }

    private async Task RunAsync(Recording run)
    {
        using var lease = _activity.Acquire("voice");
        var frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(run.Access.BufferPackets)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });
        _capturing = true;
        var capture = Task.Run(() => CaptureAsync(run, frames.Writer));
        try
        {
            var text = await _client.TranscribeAsync(run.Access, frames.Reader,
                max => run.Control.MaxMs = max,
                partial => _chat.PostToUi(() => { if (_run == run && Phase != VoicePhase.Failed) Transcript = partial; }),
                run.Cts.Token);
            if (_run != run) return;
            var limited = run.Control.ElapsedMs >= run.Control.MaxMs;
            if (limited) Notify("已达单次录音上限，识别结果已填入", false);
            Commit(run, text, run.SendRequested && !limited);
        }
        catch (OperationCanceledException) when (run.Cts.IsCancellationRequested)
        {
            Fail(run, run.CaptureError ?? "finalize_timeout");
        }
        catch (VoiceException e)
        {
            run.Cts.Cancel();
            var code = run.CaptureError ?? e.Code;
            if (_run == run && run.Access is OfficialVoiceChannel && code is "auth_expired" or "not_eligible" or "quota_exceeded" or "disabled")
            {
                _authBlocked = true;
                var refresh = RefreshStatusAsync();
                if (code == "auth_expired")
                {
                    await Task.WhenAny(refresh, Task.Delay(2500));
                    if (_settings.IsLoggedIn) code = "network_error";
                }
            }
            Fail(run, code);
        }
        finally
        {
            // A network failure mid-take must release the microphone too.
            run.Cts.Cancel();
            await capture;
            _capturing = false;
            OnPropertyChanged(nameof(CanStart));
            run.NavigationWatch.Dispose();
            if (_run is null && !_visible) Maintain();
        }
    }

    private async Task CaptureAsync(Recording run, ChannelWriter<byte[]> frames)
    {
        try
        {
            await _capture.RecordAsync(run.Control, frames, run.Cts.Token).ConfigureAwait(false);
            // Bound draining the startup queue at 2x plus the final response.
            run.Cts.CancelAfter(run.Access.StartupMs + 10_000);
            frames.TryComplete();
        }
        catch (VoiceException e)
        {
            run.CaptureError = e.Code;
            run.Cts.Cancel();
            frames.TryComplete();
        }
        catch (OperationCanceledException) when (run.Cts.IsCancellationRequested)
        {
            frames.TryComplete();
        }
        catch (Exception)
        {
            // Device and driver failures surface from WinRT as arbitrary COM errors.
            run.CaptureError = "recording_error";
            run.Cts.Cancel();
            frames.TryComplete();
        }
        finally
        {
            _chat.PostToUi(() => { if (_run == run && Phase == VoicePhase.Recording) Phase = VoicePhase.Recognizing; });
        }
    }

    private void Meter(Recording run, int elapsedMs, float level)
    {
        Waveform.Push(level);
        var seconds = elapsedMs / 1000;
        TimerText = $"{seconds / 60}:{seconds % 60:00}";
        var left = (run.Control.MaxMs - elapsedMs + 999) / 1000;
        RemainingText = left <= 10 ? $"剩余 {Math.Max(left, 0)} 秒" : null;
    }

    [RelayCommand]
    private void Finish() => End(send: false);

    [RelayCommand]
    private void SendNow() => End(send: true);

    private void End(bool send)
    {
        if (_run is not { } run || Phase != VoicePhase.Recording) return;
        run.SendRequested = send && !_composer.IsSending && !_composer.IsWaitingForAnswer;
        run.Control.Stop();
        Phase = VoicePhase.Recognizing;
    }

    /// <summary>Esc, 舍弃, and every invalidation: the take ends and its result is dropped.</summary>
    [RelayCommand]
    public void Cancel()
    {
        if (_run is not { } run) return;
        _run = null;
        run.Cts.Cancel();
        Reset();
    }

    [RelayCommand]
    private void Keep()
    {
        if (_run is { } run && Phase == VoicePhase.Failed) Commit(run, Transcript, send: false);
    }

    private void Reset()
    {
        Phase = VoicePhase.Idle;
        Transcript = "";
        FailureText = null;
        RemainingText = null;
    }

    private void Fail(Recording run, string code)
    {
        if (_run != run) return;
        if (string.IsNullOrWhiteSpace(Transcript))
        {
            _run = null;
            Reset();
            Notify(VoiceText.Error(code), true, code == "permission_denied");
            return;
        }
        FailureText = VoiceText.Error(code);
        Phase = VoicePhase.Failed;
    }

    private void Commit(Recording run, string text, bool send)
    {
        _run = null;
        Reset();
        var t = run.Target;
        text = text.Trim();
        if (text.Length == 0 || t.Generation != _settings.AccountSessionGeneration
            || t.Navigation != _chat.NavigationToken || !IsMicVisible) return;

        var current = _composer.Text ?? "";
        var draftChanged = current != t.Text;
        var start = draftChanged ? current.Length : t.SelectionStart;
        var end = draftChanged ? current.Length : t.SelectionEnd;
        _composer.Text = Merge(current, start, end, text, out var caret);
        CaretRequested?.Invoke(caret);

        if (!send || draftChanged || t.Streaming || _composer.IsSending || _composer.IsWaitingForAnswer
            || t.ProviderId != _chat.ActiveProvider?.Id || t.ModelId != _chat.ActiveModel?.Id
            || t.Quote != _composer.Quote
            || !t.Attachments.SequenceEqual(_composer.Attachments)
            || !t.Artifacts.SequenceEqual(_composer.ArtifactReferences)) return;
        if (_composer.SendCommand.CanExecute(null)) _composer.SendCommand.Execute(null);
    }

    /// <summary>Replaces the selection; a space only goes between two letters or digits of a spaced script.</summary>
    internal static string Merge(string draft, int start, int end, string text, out int caret)
    {
        var before = draft[..start];
        var after = draft[end..];
        if (before.Length > 0 && char.IsAsciiLetterOrDigit(before[^1]) && char.IsAsciiLetterOrDigit(text[0])) text = " " + text;
        if (after.Length > 0 && char.IsAsciiLetterOrDigit(after[0]) && char.IsAsciiLetterOrDigit(text[^1])) text += " ";
        caret = before.Length + text.Length;
        return before + text + after;
    }

    private void Notify(string text, bool error, bool microphoneSettings = false) =>
        NoticeRaised?.Invoke(new VoiceNotice(text, error, microphoneSettings));

    // ---- Standby connection ----

    /// <summary>Main window shown or hidden (minimized, tray). Hidden keeps a take running.</summary>
    public void SetVisible(bool visible)
    {
        _visible = visible;
        Maintain();
    }

    /// <summary>Workstation lock: no take survives it and nothing reconnects until unlock.</summary>
    public void SetLocked(bool locked)
    {
        _locked = locked;
        if (locked) Suspend();
        else Resume();
    }

    public void Resume()
    {
        _suspended = false;
        OnPropertyChanged(nameof(CanStart));
        Maintain();
    }

    /// <summary>Sleep, lock and exit: drop the take and the connection at once.</summary>
    public void Suspend()
    {
        _suspended = true;
        OnPropertyChanged(nameof(CanStart));
        Cancel();
        ReleaseChannel();
    }

    private void Maintain()
    {
        if (_suspended || _locked) return;
        if (_settings.VoiceRoute == SettingsViewModel.VoiceOfficial && _settings.VoiceOfficialConsent
            && _settings.IsLoggedIn && _settings.AccountStatus is null)
            _ = RefreshStatusAsync();
        if (!OfficialEligible)
        {
            // Lock, sign-out and revoked consent cancel the take first; anything else lets it finish.
            if (_run is null) ReleaseChannel();
            return;
        }
        if (_visible)
        {
            _detach?.Cancel();
            EnsureChannel();
        }
        else if (_run is null)
        {
            _ = DetachLaterAsync();
        }
    }

    private OfficialVoiceChannel? EnsureChannel()
    {
        if (!OfficialEligible || _authBlocked || _suspended) return null;
        var generation = _settings.AccountSessionGeneration;
        if (_channel is { } live && live.State != VoiceConnection.Closed && _channelGeneration == generation) return live;
        _channel?.Disconnect("released");
        _retryGeneration++;
        var channel = _client.PrepareOfficial();
        _channel = channel;
        _channelGeneration = generation;
        _ = WatchAsync(channel);
        return channel;
    }

    private async Task WatchAsync(OfficialVoiceChannel channel)
    {
        try
        {
            await channel.Ready;
            if (_channel == channel) _failures = 0;
        }
        catch (VoiceException)
        {
        }
        var code = await channel.Closed;
        if (_channel != channel) return;
        _channel = null;
        if (code is "auth_expired" or "not_eligible" or "disabled" or "quota_exceeded")
        {
            _authBlocked = true;
            if (_run?.Access != channel) _ = RefreshStatusAsync();
            return;
        }
        if (!channel.Retryable || _failures >= 3) return;
        var retry = ++_retryGeneration;
        await Task.Delay(1000 << _failures++);
        if (retry == _retryGeneration && _channel is null && _visible) EnsureChannel();
    }

    private async Task DetachLaterAsync()
    {
        _detach?.Cancel();
        var detach = _detach = new CancellationTokenSource();
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), detach.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_detach == detach && _run is null && !_visible) ReleaseChannel();
    }

    private void ReleaseChannel()
    {
        _retryGeneration++;
        _detach?.Cancel();
        _detach = null;
        _channel?.Disconnect("released");
        _channel = null;
    }

    private async Task RefreshStatusAsync()
    {
        try
        {
            await _settings.RefreshAccountStatusAsync(force: true);
        }
        catch (Exception)
        {
            // A failed background refresh keeps the last known allowance; the next take reports its own error.
        }
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SettingsViewModel.VoiceIsNew):
                OnPropertyChanged(nameof(IsNew));
                break;
            case nameof(SettingsViewModel.AccountSessionGeneration):
                _authBlocked = false;
                if (_run is { } run && run.Target.Generation != _settings.AccountSessionGeneration) Cancel();
                ReleaseChannel();
                Maintain();
                RaiseSetupChanged();
                break;
            case nameof(SettingsViewModel.AccountStatus):
                Maintain();
                RaiseSetupChanged();
                break;
        }
    }

    private void OnConfigurationChanged()
    {
        _authBlocked = false;
        // Revoking consent, removing the key or switching service stops what is running.
        if (_run is { } run && (run.Access is OfficialVoiceChannel ? !OfficialEligible : !_settings.HasVoiceKey
            || _settings.VoiceRoute != SettingsViewModel.VoiceCustom)) Cancel();
        if (_settings.VoiceRoute != SettingsViewModel.VoiceOfficial || !_settings.VoiceOfficialConsent) ReleaseChannel();
        Maintain();
        RaiseSetupChanged();
    }

    private void OnComposerChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ComposerViewModel.IsSlidesModeActive) or nameof(ComposerViewModel.IsImageGenerationMode)
                or nameof(ComposerViewModel.IsImageGenerationAvailable):
                OnPropertyChanged(nameof(IsMicVisible));
                if (!IsMicVisible) Cancel();
                break;
            case nameof(ComposerViewModel.IsSending) or nameof(ComposerViewModel.IsWaitingForAnswer):
                OnPropertyChanged(nameof(CanSendNow));
                break;
        }
    }

    private void RaiseSetupChanged()
    {
        OnPropertyChanged(nameof(SetupAllowanceText));
        OnPropertyChanged(nameof(NeedsLogin));
        OnPropertyChanged(nameof(NeedsSupport));
        OnPropertyChanged(nameof(CanChooseOfficial));
        OnPropertyChanged(nameof(HasVoiceKey));
    }

    private sealed record VoiceTarget(
        long Generation,
        CancellationToken Navigation,
        string Text,
        int SelectionStart,
        int SelectionEnd,
        string? ProviderId,
        string? ModelId,
        string? Quote,
        Attachment[] Attachments,
        ArtifactReferenceViewModel[] Artifacts,
        bool Streaming);

    private sealed class Recording(VoiceTarget target, VoiceAccess access, VoiceCaptureControl control)
    {
        public VoiceTarget Target { get; } = target;
        public VoiceAccess Access { get; } = access;
        public VoiceCaptureControl Control { get; } = control;
        public CancellationTokenSource Cts { get; } = new();
        public CancellationTokenRegistration NavigationWatch { get; set; }
        public bool SendRequested { get; set; }
        public volatile string? CaptureError;
    }
}
