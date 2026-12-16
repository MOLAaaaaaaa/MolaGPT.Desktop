using CommunityToolkit.Mvvm.ComponentModel;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Tools;

namespace MolaGPT.ViewModels;

public sealed partial class SettingsViewModel
{
    private readonly ApprovalModeState? _approvalMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoiceIsNew))]
    [NotifyPropertyChangedFor(nameof(HasSettingsNotice))]
    [NotifyPropertyChangedFor(nameof(ChatNeedsAttention))]
    private bool _voiceSeen;

    partial void OnVoiceSeenChanged(bool value)
    {
        if (!_loadingSettings && value) _settingsRepo?.Set("voice_seen", "true");
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LibraryIsNew))]
    [NotifyPropertyChangedFor(nameof(HasSettingsNotice))]
    private bool _librarySeen;

    partial void OnLibrarySeenChanged(bool value)
    {
        if (!_loadingSettings && value) _settingsRepo?.Set("library_seen", "true");
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoteControlIsNew))]
    [NotifyPropertyChangedFor(nameof(HasSettingsNotice))]
    private bool _remoteControlSeen;

    partial void OnRemoteControlSeenChanged(bool value)
    {
        if (!_loadingSettings && value) _settingsRepo?.Set("remote_control_seen", "true");
    }

    public bool VoiceIsNew => ShowStatusDots && !VoiceSeen;
    public bool LibraryIsNew => ShowStatusDots && IsLoggedIn && !LibrarySeen;
    public bool RemoteControlIsNew => ShowStatusDots && !RemoteControlSeen;
    public bool ChatNeedsAttention => VoiceIsNew || VoiceNeedsKey;
    public bool VoiceNeedsKey => ShowStatusDots && IsVoiceCustom && !HasVoiceKey;
    public bool SelectionNeedsModel => ShowStatusDots && SelectionEnabled && SelectionModelMissing;
    public bool VisionNeedsModel => ShowStatusDots && VisionProxyEnabled
        && (VisionProxyProviderId is not { } provider || VisionProxyModelId is not { } model
            || _providerRegistry?.FindModel(provider, model) is not { Provider: IOneShotTarget, Model.SupportsVision: true });
    public bool ImageGenerationNeedsSetup => ShowStatusDots && ImageGenerationEnabled && !IsImageGenerationConfigured;
    public bool ApprovalNeedsModel => ShowStatusDots
        && (_approvalMode?.Mode ?? ApprovalModeState.Default) == ToolPermissionMode.AutoReview && IsReviewModelMissing;
}
