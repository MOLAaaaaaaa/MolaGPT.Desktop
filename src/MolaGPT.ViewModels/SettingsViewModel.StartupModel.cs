using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using MolaGPT.Core.Chat;

namespace MolaGPT.ViewModels;

/// <summary>The model selected when the app starts. Read by
/// <see cref="ChatViewModel"/> straight from the settings table.</summary>
public sealed partial class SettingsViewModel
{
    public const string StartupProviderIdKey = "startup_provider_id";
    public const string StartupModelIdKey = "startup_model_id";

    private string? _startupProviderId;
    private string? _startupModelId;

    public ObservableCollection<TitleProviderModelOption> StartupModels { get; } = [];

    [ObservableProperty] private TitleProviderModelOption? _selectedStartupModel;

    private void LoadStartupModelSettings()
    {
        if (_settingsRepo is null) return;
        _startupProviderId = _settingsRepo.Get(StartupProviderIdKey);
        _startupModelId = _settingsRepo.Get(StartupModelIdKey);
    }

    public void RefreshStartupModels()
    {
        var wasLoading = _loadingSettings;
        _loadingSettings = true;
        try
        {
            StartupModels.Clear();
            var automatic = new TitleProviderModelOption(null, null, "自动");
            StartupModels.Add(automatic);
            if (_providerRegistry is not null)
            {
                foreach (var provider in _providerRegistry.Providers
                             .Where(p => p.Kind != ProviderKind.ExternalAgent
                                         && (ShowAccountFeatures || !MolaGptProviderIds.IsMolaGptAccount(p.Id)))
                             .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
                {
                    foreach (var model in provider.Models)
                        StartupModels.Add(new TitleProviderModelOption(
                            provider.Id, model.Id, $"{provider.DisplayName} / {model.DisplayName}"));
                }
            }

            var selected = _startupModelId is null
                ? automatic
                : StartupModels.FirstOrDefault(option =>
                    string.Equals(option.ProviderId, _startupProviderId, StringComparison.Ordinal)
                    && string.Equals(option.ModelId, _startupModelId, StringComparison.Ordinal));
            // Kept rather than forgotten: Chat and Work register after sign-in, so a
            // model missing right now may only be late.
            if (selected is null)
            {
                selected = new TitleProviderModelOption(
                    _startupProviderId, _startupModelId,
                    $"{_startupProviderId} / {_startupModelId}（不可用）");
                StartupModels.Add(selected);
            }
            SelectedStartupModel = selected;
        }
        finally
        {
            _loadingSettings = wasLoading;
        }
    }

    partial void OnSelectedStartupModelChanged(TitleProviderModelOption? value)
    {
        if (_loadingSettings || value is null) return;
        _startupProviderId = value.ProviderId;
        _startupModelId = value.ModelId;
        SetOrRemove(StartupProviderIdKey, _startupProviderId);
        SetOrRemove(StartupModelIdKey, _startupModelId);
    }
}
