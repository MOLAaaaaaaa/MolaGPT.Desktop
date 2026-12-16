using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Voice;

namespace MolaGPT.ViewModels;

public sealed partial class SettingsViewModel
{
    public const string VoiceOfficial = "official";
    public const string VoiceCustom = "custom";
    private const string VoiceRouteKey = "voice_route";
    private const string VoiceConsentKey = "voice_official_consent";
    private const string VoiceKeySecret = "voice.doubao_api_key";

    private string? _voiceRoute;
    private bool _voiceOfficialConsent;
    private int _voiceKeyVersion;
    private CancellationTokenSource? _verification;

    private void CancelVerification()
    {
        _voiceKeyVersion++;
        _verification?.Cancel();
        _verification = null;
        IsVerifyingVoiceKey = false;
        VoiceKeyStatus = null;
    }

    /// <summary>Raised when the route, consent or key changes, so running voice connections stop at once.</summary>
    public event EventHandler? VoiceConfigurationChanged;

    /// <summary>Opens a Doubao session without audio. Wired by the host.</summary>
    public Func<string, CancellationToken, Task>? VoiceKeyVerifier { get; set; }

    /// <summary>Null until the user picks a service on first use.</summary>
    public string? VoiceRoute
    {
        get => _voiceRoute;
        set
        {
            if (value == _voiceRoute) return;
            _voiceRoute = value;
            if (value is not null) VoiceSeen = true;
            _settingsRepo?.Set(VoiceRouteKey, value ?? "");
            CancelVerification();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsVoiceOfficial));
            OnPropertyChanged(nameof(IsVoiceCustom));
            OnPropertyChanged(nameof(VoiceNeedsKey));
            OnPropertyChanged(nameof(ChatNeedsAttention));
            OnPropertyChanged(nameof(VoicePrivacyText));
            VoiceConfigurationChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsVoiceOfficial
    {
        get => VoiceRoute != VoiceCustom;
        set { if (value) VoiceRoute = VoiceOfficial; }
    }

    public bool IsVoiceCustom
    {
        get => VoiceRoute == VoiceCustom;
        set { if (value) VoiceRoute = VoiceCustom; }
    }

    public bool VoiceOfficialConsent
    {
        get => _voiceOfficialConsent;
        set
        {
            if (value == _voiceOfficialConsent) return;
            _voiceOfficialConsent = value;
            _settingsRepo?.Set(VoiceConsentKey, value.ToString());
            OnPropertyChanged();
            VoiceConfigurationChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string VoiceAllowanceText => VoiceText.Allowance(IsLoggedIn, AccountStatus?.Voice);
    public string VoicePrivacyText => IsVoiceCustom ? VoiceText.CustomPrivacy : VoiceText.OfficialPrivacy;

    public bool HasVoiceKey => !string.IsNullOrEmpty(LoadVoiceKey());
    public string VoiceKeyPlaceholder => HasVoiceKey ? "已保存，输入新 Key 可替换" : "粘贴 API Key";

    public string? LoadVoiceKey()
    {
        try { return _credentialStore?.LoadSecret(VoiceKeySecret); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    [ObservableProperty] private string _voiceKeyInput = "";
    [ObservableProperty] private string? _voiceKeyStatus;
    [ObservableProperty] private bool _isVoiceKeyStatusError;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(VerifyVoiceKeyCommand))]
    private bool _isVerifyingVoiceKey;

    partial void OnVoiceKeyInputChanged(string value)
    {
        // A result for text the user has since edited must not be saved.
        CancelVerification();
        VerifyVoiceKeyCommand.NotifyCanExecuteChanged();
    }

    private void LoadVoiceSettings()
    {
        if (_settingsRepo is null) return;
        var route = _settingsRepo.Get(VoiceRouteKey);
        _voiceRoute = route is VoiceOfficial or VoiceCustom ? route : null;
        _voiceOfficialConsent = bool.TryParse(_settingsRepo.Get(VoiceConsentKey), out var consent) && consent;
    }

    private bool CanVerifyVoiceKey() => !IsVerifyingVoiceKey && VoiceKeyInput.Trim().Length > 0 && VoiceKeyVerifier is not null;

    [RelayCommand(CanExecute = nameof(CanVerifyVoiceKey))]
    private async Task VerifyVoiceKeyAsync()
    {
        var key = VoiceKeyInput.Trim();
        var version = ++_voiceKeyVersion;
        IsVerifyingVoiceKey = true;
        VoiceKeyStatus = "正在验证";
        IsVoiceKeyStatusError = false;
        string? error = null;
        try
        {
            using var timeout = _verification = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await VoiceKeyVerifier!(key, timeout.Token);
        }
        catch (VoiceException e)
        {
            error = VoiceText.Error(e.Code);
        }
        catch (OperationCanceledException)
        {
            error = VoiceText.Error("connect_timeout");
        }
        finally
        {
            if (version == _voiceKeyVersion) _verification = null;
        }
        if (version != _voiceKeyVersion) return;
        IsVerifyingVoiceKey = false;
        if (error is not null)
        {
            // The previously saved key stays usable.
            VoiceKeyStatus = error;
            IsVoiceKeyStatusError = true;
            return;
        }
        try
        {
            _credentialStore?.SaveSecret(VoiceKeySecret, key);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            VoiceKeyStatus = VoiceText.Error("storage_error");
            IsVoiceKeyStatusError = true;
            return;
        }
        VoiceRoute = VoiceCustom;
        VoiceKeyInput = "";
        VoiceKeyStatus = "已保存";
        IsVoiceKeyStatusError = false;
        OnPropertyChanged(nameof(HasVoiceKey));
        OnPropertyChanged(nameof(VoiceNeedsKey));
        OnPropertyChanged(nameof(ChatNeedsAttention));
        OnPropertyChanged(nameof(VoiceKeyPlaceholder));
        VoiceConfigurationChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RemoveVoiceKey()
    {
        AbandonVoiceKeyVerification();
        try { _credentialStore?.RemoveSecret(VoiceKeySecret); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            VoiceKeyStatus = VoiceText.Error("storage_error");
            IsVoiceKeyStatusError = true;
            return;
        }
        OnPropertyChanged(nameof(HasVoiceKey));
        OnPropertyChanged(nameof(VoiceNeedsKey));
        OnPropertyChanged(nameof(ChatNeedsAttention));
        OnPropertyChanged(nameof(VoiceKeyPlaceholder));
        VoiceConfigurationChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RevokeVoiceConsent() => VoiceOfficialConsent = false;

    /// <summary>Called when the settings window closes: an unfinished verification must not save later.</summary>
    public void AbandonVoiceKeyVerification()
    {
        CancelVerification();
        VoiceKeyInput = "";
    }
}
