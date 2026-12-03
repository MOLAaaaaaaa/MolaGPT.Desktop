using Avalonia.Interactivity;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Models;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

/// <summary>
/// The「MolaGPT 账号」connection method: the signed-in account supplies the API key and
/// models, so the editor shows the account in place of the address, key and header fields.
/// The saved row is an ordinary OpenAI-compatible provider pointing at the MolaGPT API.
/// </summary>
public partial class SettingsWindow
{
    private const string MolaApiBaseUrl = "https://chatgpt.wljay.cn/";
    private const string MolaApiName = "MolaGPT API";
    /// <summary>The account key this device uses; connecting again reuses it instead of adding keys.</summary>
    private const string MolaApiKeyName = "MolaGPT Desktop";
    private int _molaApiFill;
    private bool _molaConnecting;
    private string? _molaKeyName;

    private bool EditingMola =>
        _editingProviderPurpose != "image"
        && PART_ProviderMolaSource.IsChecked == true;

    private static bool IsMolaApiEntry(ProviderEntry entry) =>
        !ProviderPurpose.IsImage(entry.Purpose)
        && string.Equals(entry.Type, "openai-compat", StringComparison.OrdinalIgnoreCase)
        && string.Equals(NormalizeUrl(entry.BaseUrl), NormalizeUrl(MolaApiBaseUrl), StringComparison.OrdinalIgnoreCase);

    private static bool IsMolaKey(string? key) => key?.StartsWith("mola-sk-", StringComparison.Ordinal) == true;

    private void InitializeMolaApi()
    {
        PART_MolaConnect.Click += OnMolaPrimaryClick;
        PART_MolaReconnect.Click += (_, _) => _ = ConnectMolaApiAsync();
        PART_MolaManage.Click += async (_, _) => await OpenApiKeysAsync();
        // The connected line counts the models, so it follows additions and removals.
        _providerModels.CollectionChanged += (_, _) =>
        {
            if (!_loadingProviderForm && EditingMola) UpdateMolaUi();
        };
    }

    /// <summary>Called when an editor opens: forget the previous editor's connection attempt.</summary>
    private void ResetMolaConnection()
    {
        _molaApiFill++;
        _molaConnecting = false;
        _molaKeyName = null;
    }

    private void UpdateMolaSourceVisibility() =>
        PART_ProviderMolaSource.IsVisible = _editingProviderPurpose != "image"
            && (EditingMola || (_auth is not null && _settings.IsLoggedIn && _settings.AccountStatus?.ApiAccessState is not null));

    /// <summary>The account status usually arrives at startup; when it has not, read it once so the
    /// option can still appear in an editor that is already open.</summary>
    private async Task RefreshMolaSourceAsync()
    {
        UpdateMolaSourceVisibility();
        if (_auth is null || !_settings.IsLoggedIn || _settings.AccountStatus is not null) return;
        // A failed read only leaves the option hidden; the account page reports status errors.
        try { await _settings.RefreshAccountStatusAsync(); }
        catch (Exception) { return; }
        if (!PART_ProviderEditor.IsVisible) return;
        UpdateMolaSourceVisibility();
        UpdateMolaUi();
    }

    /// <summary>Fills the hidden address fields so the row saves like any OpenAI-compatible provider.</summary>
    private void ApplyMolaEndpoint()
    {
        PART_ProviderType.SelectedIndex = ProviderTypeIndex("openai-compat");
        PART_ProviderBaseUrl.Text = MolaApiBaseUrl;
        PART_ProviderHttps.IsChecked = true;
        PART_ProviderApiPath.Text = ProviderConnection.DefaultApiPath(ProviderPurpose.Chat, "openai-compat");
    }

    private void UpdateMolaUi()
    {
        var mola = EditingMola;
        PART_MolaPanel.IsVisible = mola;
        if (!mola) return;

        var status = _settings.AccountStatus;
        var state = status?.ApiAccessState;
        var user = _settings.MolaGptUsername ?? "MolaGPT 账号";
        var tier = status?.Membership?.TierLabel ?? (status?.IsDonor == true ? "支持者" : "普通账户");
        var key = PART_ProviderApiKey.Text;
        var signedIn = _auth is not null && _settings.IsLoggedIn;

        PART_MolaConnect.IsVisible = true;
        PART_MolaConnect.IsEnabled = true;
        PART_MolaConnect.Content = "连接";
        PART_MolaReconnect.IsVisible = false;
        PART_MolaManage.IsVisible = signedIn;

        if (_molaConnecting)
        {
            PART_MolaStatus.Text = "正在连接…";
            PART_MolaDetail.Text = "正在从账号取回 API 密钥和可用模型。";
            PART_MolaConnect.Content = "连接中…";
            PART_MolaConnect.IsEnabled = false;
        }
        else if (!signedIn)
        {
            PART_MolaStatus.Text = "未登录";
            PART_MolaDetail.Text = "登录 MolaGPT 账号后，可以用账户额度接入 API。";
            PART_MolaConnect.IsVisible = false;
        }
        else if (state == "ineligible")
        {
            PART_MolaStatus.Text = $"{user} · {tier}";
            PART_MolaDetail.Text = "API 目前向支持者开放。成为支持者后，可以用账户额度在这里和其他应用里调用模型。";
            PART_MolaConnect.Content = "了解支持方案";
            PART_MolaManage.IsVisible = false;
        }
        else if (state == "restricted")
        {
            PART_MolaStatus.Text = $"{user} · API 受限";
            PART_MolaDetail.Text = "账户当前存在使用限制，暂时无法接入 API。";
            PART_MolaConnect.IsVisible = false;
        }
        else if (IsMolaKey(key))
        {
            PART_MolaStatus.Text = $"已连接 · {user}";
            PART_MolaDetail.Text = $"密钥 {(_molaKeyName is null ? string.Empty : _molaKeyName + " · ")}{key![..12]}… · {_providerModels.Count} 个模型";
            PART_MolaConnect.IsVisible = false;
            PART_MolaReconnect.IsVisible = true;
        }
        else if (state == "enabled")
        {
            PART_MolaStatus.Text = $"{user} · {tier}";
            PART_MolaDetail.Text = "使用账户额度调用 MolaGPT API 的模型，密钥由账号自动生成。";
        }
        else
        {
            PART_MolaStatus.Text = user;
            PART_MolaDetail.Text = "正在读取账号的 API 权限…";
            PART_MolaConnect.IsVisible = false;
        }
    }

    private void OnMolaPrimaryClick(object? sender, RoutedEventArgs e)
    {
        if (_settings.AccountStatus?.ApiAccessState == "ineligible") SupportRequested?.Invoke(this, EventArgs.Empty);
        else _ = ConnectMolaApiAsync();
    }

    private async Task ConnectMolaApiAsync()
    {
        if (_auth is null || _molaConnecting) return;
        var fill = ++_molaApiFill;
        var editing = _editingProvider;
        bool Current() => fill == _molaApiFill && PART_ProviderEditor.IsVisible && _editingProvider == editing && EditingMola;

        _molaConnecting = true;
        PART_ProviderError.IsVisible = false;
        PART_ProviderStatus.IsVisible = false;
        UpdateMolaUi();
        try
        {
            var grant = await _auth.GetOrCreateApiKeyAsync(MolaApiKeyName);
            if (!Current()) return;
            ApplyMolaEndpoint();
            PART_ProviderApiKey.Text = grant.Secret;
            _molaKeyName = grant.KeyName;
            // Keep rows the user already tuned; drop models the account can no longer call.
            var kept = _providerModels.GroupBy(row => row.Id).ToDictionary(group => group.Key, group => group.First());
            _loadingProviderForm = true;
            try
            {
                _providerModels.Clear();
                foreach (var model in grant.Models)
                    _providerModels.Add(kept.TryGetValue(model.Id, out var row) ? row : CreateModelRow(new ProviderModelEntry(
                        model.Id, model.Name, Vision: model.Vision, ContextWindow: model.ContextWindow,
                        Thinking: model.Reasoning, ReasoningEffort: model.Reasoning, Tools: true)));
            }
            finally
            {
                _loadingProviderForm = false;
            }
            RefreshProviderModelEmptyState();
            ShowProviderStatus(grant.Created
                ? $"已创建密钥「{grant.KeyName}」，保存后可在模型选择器中使用。"
                : "已连接，保存后可在模型选择器中使用。");
        }
        catch (Exception ex)
        {
            if (Current())
                FailProviderEdit(ex is MolaGptAuthExpiredException ? "MolaGPT 登录已过期，请重新登录后再试。" : ex.Message);
        }
        finally
        {
            if (fill == _molaApiFill)
            {
                _molaConnecting = false;
                if (PART_ProviderEditor.IsVisible) UpdateMolaUi();
            }
        }
    }
}
