using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MolaGPT.Core.Auth;
using MolaGPT.Core.Chat;

using MolaGPT.Core.Chat.Providers;
using MolaGPT.Desktop.Services;


namespace MolaGPT.App.Views;

/// <summary>
/// The MolaGPT 账号 page: who is signed in, what the account has left, and the
/// account-only switches (对话云同步, Tracks). Usage used to live in a separate
/// window off the title bar, so the same account was managed in two places.
/// </summary>
public partial class SettingsWindow
{
    private readonly ObservableCollection<AccountModelRow> _accountModels = [];
    private int _usageRequest;
    private bool _hasUsageData;
    private long _usageSessionGeneration = -1;
    private readonly DispatcherTimer _creditsRefreshTimer = new();
    private MolaGptCredits? _displayedCredits;
    private long? _expiredCreditsRefreshAt;
    private bool _apiKeysEntryVisible;

    private void InitializeAccountPage()
    {
        PART_SyncNow.Click += OnSyncNowClick;
        PART_SyncConversations.Click += OnSyncConversationsClick;
        PART_UsageModels.ItemsSource = _accountModels;
        PART_AccountAction.Click += (_, _) => AccountRequested?.Invoke(this, EventArgs.Empty);
        PART_Logout.Click += OnLogoutClick;
        PART_AccountSecurity.Click += async (_, _) => await OpenAccountSecurityAsync();
        PART_AccountSecurityDetail.Click += async (_, _) => await OpenAccountSecurityAsync();
        PART_AccountApiKeys.Click += async (_, _) => await OpenApiKeysAsync();
        PART_AccountLibrary.Click += async (_, _) => await OpenLibraryAsync();
        PART_RefreshUsage.Click += (_, _) => _ = RefreshUsageAsync(force: true);
        PART_OpenSupport.Click += (_, _) => SupportRequested?.Invoke(this, EventArgs.Empty);
        _creditsRefreshTimer.Tick += (_, _) => UpdateCreditsRefresh();
        Closed += (_, _) => _creditsRefreshTimer.Stop();
        Activated += (_, _) =>
        {
            if (PART_AccountNav.IsSelected) RefreshAccountUi();
        };
        PART_OpenGitHubStar.Click += (_, _) =>
        {
            _settings.GitHubStarPromptShown = true;
            CommunityLinks.TryOpenBrowser(CommunityLinks.GitHubUrl);
        };
    }

    internal void OpenAccountPage() => SelectSettingsPage(PART_AccountNav);

    internal void RefreshAccountUi()
    {
        var loggedIn = _settings.IsLoggedIn;
        var username = _settings.MolaGptUsername;
        var generation = _settings.AccountSessionGeneration;
        if (_usageSessionGeneration != generation)
        {
            _usageSessionGeneration = generation;
            _hasUsageData = false;
            _usageRequest++;
            _accountModels.Clear();
            _displayedCredits = null;
            _expiredCreditsRefreshAt = null;
            _apiKeysEntryVisible = false;
            _creditsRefreshTimer.Stop();
            if (HasPageContent(PAGE_Account))
            {
                SetUsageLoading(false);
                ShowUsageEmpty(null);
                PART_RefreshUsage.IsEnabled = true;
                PART_CloudSyncStatus.Text = string.Empty;
                UpdateAccountSecurityBanner(null);
            }
        }

        var name = string.IsNullOrWhiteSpace(username) ? "MolaGPT 用户" : username;
        PART_AccountNavName.Text = loggedIn ? name : "登录 MolaGPT";
        UpdateSearchStatusHint();
        if (!HasPageContent(PAGE_Account)) return;
        PART_AccountStatus.Text = loggedIn ? name : "MolaGPT 账号";
        PART_AccountAction.IsVisible = !loggedIn;
        PART_AccountSecurity.IsVisible = loggedIn;
        PART_AccountApiKeys.IsVisible = loggedIn && _apiKeysEntryVisible;
        PART_AccountLibrary.IsVisible = loggedIn && _auth is not null;
        // Signed out there are no link buttons, so the long hint may use the whole row.
        PART_AccountIdentity.MaxWidth = loggedIn ? 260 : double.PositiveInfinity;
        PART_AccountBadgeDot.IsVisible = loggedIn;
        PART_UsageSection.IsVisible = loggedIn && _settings.CanReadAccountStatus;
        PART_Logout.IsVisible = loggedIn && _auth is not null;

        if (loggedIn)
        {
            // The badge is filled in by the usage fetch; until then it only says
            // the session is live.
            if (_settings.AccountStatus is null) PART_AccountDetail.Text = "已登录";
            if (IsPageActive(PAGE_Account)) _ = RefreshUsageAsync(force: false);
            return;
        }

        PART_AccountDetail.Text = "登录后可在桌面端使用 MolaGPT 的模型、对话同步与个性化记忆。";
        UpdateAccountSecurityBanner(null);
        PART_CloudSyncStatus.Text = string.Empty;
        _usageRequest++;
        _displayedCredits = null;
        _creditsRefreshTimer.Stop();
        _accountModels.Clear();
    }

    private async Task RefreshUsageAsync(bool force)
    {
        if (!_settings.CanReadAccountStatus || !_settings.IsLoggedIn || !HasPageContent(PAGE_Account)) return;
        if (!force && !PART_RefreshUsage.IsEnabled) return;

        var request = ++_usageRequest;
        var generation = _settings.AccountSessionGeneration;
        PART_RefreshUsage.IsEnabled = false;
        if (!_hasUsageData) SetUsageLoading(true);

        MolaGptStatus? status;
        try
        {
            status = await _settings.RefreshAccountStatusAsync(force);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is MolaGptAuthExpiredException
            or ChatRequestException { Error.InvalidatesAccountSession: true })
        {
            if (request != _usageRequest || generation != _settings.AccountSessionGeneration) return;
            ShowUsageEmpty("登录已过期，请重新登录。");
            return;
        }
        catch (Exception ex)
        {
            if (request != _usageRequest || generation != _settings.AccountSessionGeneration) return;
            if (_hasUsageData) ShowUsageStatus($"刷新失败，仍显示上次用量：{ex.Message}");
            else ShowUsageEmpty($"无法获取用量：{ex.Message}");
            return;
        }
        finally
        {
            if (request == _usageRequest)
            {
                SetUsageLoading(false);
                PART_RefreshUsage.IsEnabled = true;
            }
        }

        if (status is null || request != _usageRequest || generation != _settings.AccountSessionGeneration) return;
        _hasUsageData = true;
        PART_AccountDetail.Text = status.Unlimited ? "无限制账户" : status.IsDonor ? "支持者" : "已注册用户";
        UpdateAccountSecurityBanner(status.WorkSecurityStatus);
        _apiKeysEntryVisible = status.ApiAccessState is not null;
        PART_AccountApiKeys.IsVisible = _settings.IsLoggedIn && _apiKeysEntryVisible;
        if (status.Membership is { } membership && !status.Unlimited)
            PART_AccountDetail.Text = membership.TierLabel
                + (membership.ExpiryLabel.Length == 0 ? string.Empty : " · " + membership.ExpiryLabel);
        ShowUsageStatus(null);

        if (status.Credits is { } credits && !status.Unlimited)
            BuildCreditRows(status, credits);
        else
            BuildLegacyRows(status);
    }

    private void BuildCreditRows(MolaGptStatus status, MolaGptCredits credits)
    {
        _accountModels.Clear();
        PART_UsageEmpty.IsVisible = false;
        PART_UsageTitle.Text = "额度用量";
        PART_UsageModelsExpander.Header = "各模型可用次数";
        PART_TotalRequests.Text = $"{credits.RemainingPercent}%";
        PART_TotalRequestsLabel.Text = "额度剩余";
        PART_TotalTokens.Text = FormatTokens(credits.TotalTokens(status.TokensUsage));
        PART_TotalTokensLabel.Text = credits.IsFixed && credits.ByModelTokens is not null ? "本周期 Tokens 用量"
            : credits.IsRolling ? $"近 {credits.WindowDays} 天 Tokens" : "今日 Tokens 用量";

        PART_CreditsTier.Text = credits.TierLabel;
        PART_CreditsWindow.Text = credits.WindowLabel;
        PART_CreditsProgress.Value = credits.RemainingPercent / 100.0;
        PART_CreditsPanel.IsVisible = credits.Allowance > 0;
        _displayedCredits = credits.Allowance > 0 ? credits : null;
        UpdateCreditsRefresh();
        PART_CreditsHint.Text = $"额度已耗尽，{credits.RecoveryLabel}。";
        PART_CreditsHint.IsVisible = credits.Exhausted;
        PART_EstimateHint.IsVisible = true;

        var rows = status.Limits
            .Where(pair => pair.Value.Enabled)
            .Select(pair => (Id: pair.Key, Limit: pair.Value, Status: status.ModelStatus.GetValueOrDefault(pair.Key)))
            .Where(row => status.IsDonor || row.Status?.Reason != "donor_only")
            .OrderBy(row => row.Status?.CreditMultiplier ?? double.MaxValue)
            .ThenBy(row => row.Limit.DisplayName, StringComparer.CurrentCulture);

        foreach (var row in rows)
        {
            var multiplier = row.Status?.CreditMultiplier;
            var uses = credits.EstimatedUses(multiplier);
            var rightText = multiplier is null
                ? "暂不可用"
                : uses == int.MaxValue
                    ? "不消耗额度"
                    : uses <= 0 ? "额度不足" : $"约 {uses} 次";

            var symbol = row.Status?.CreditSymbol;
            _accountModels.Add(new AccountModelRow
            {
                Name = row.Limit.DisplayName,
                RightText = rightText,
                HasRightText = true,
                RightIsSuccess = uses == int.MaxValue,
                RightIsError = multiplier is null || uses <= 0,
                Opacity = multiplier is null || uses <= 0 ? 0.55 : 1,
                PriceSymbol = symbol?.Length == 0 ? "限免" : symbol ?? string.Empty,
                HasPriceSymbol = symbol is not null,
                PriceIsSuccess = symbol?.Length is 0 or 1,
                PriceIsWarning = symbol?.Length == 3,
                PriceIsError = symbol?.Length >= 4,
                PricingPeriod = row.Status?.PricingPeriodLabel ?? string.Empty,
                Detail =credits.TokensFor(row.Id, status.TokensUsage) is var usedTokens && usedTokens > 0
                    ? $"{credits.SpentLabel} {FormatTokens(usedTokens)}"
                    : string.Empty
            });
        }

        // Search shares the balance but is not a model, so it never appears in the
        // per-model limits; give it its own row so its spend is visible too.
        if (credits.WebSearch is { } search)
        {
            var free = search.Uses is null;
            var exhausted = search.Uses is <= 0;
            _accountModels.Add(new AccountModelRow
            {
                Name = search.Name,
                RightText = free ? "不消耗额度" : exhausted ? "额度不足" : $"约 {search.Uses} 次",
                HasRightText = true,
                RightIsSuccess = free,
                RightIsError = exhausted,
                Opacity = exhausted ? 0.55 : 1,
                Detail = search.Calls > 0 ? $"{credits.SpentLabel} {search.Calls} 次" : string.Empty
            });
        }

        if (_accountModels.Count == 0) ShowModelsEmpty("当前账户没有可用模型");
    }

    private void UpdateCreditsRefresh()
    {
        var now = DateTimeOffset.UtcNow;
        var label = _displayedCredits?.RefreshLabel(now);
        PART_CreditsRefresh.Text = label ?? string.Empty;
        PART_CreditsRefresh.IsVisible = label is not null;

        if (!IsPageActive(PAGE_Account) || _displayedCredits?.NextRefreshAt is not { } at)
        {
            _creditsRefreshTimer.Stop();
            return;
        }

        var seconds = at - now.ToUnixTimeSeconds();
        if (seconds <= 0)
        {
            _creditsRefreshTimer.Stop();
            if (_expiredCreditsRefreshAt != at)
            {
                _expiredCreditsRefreshAt = at;
                _ = RefreshUsageAsync(force: true);
            }
            return;
        }

        _creditsRefreshTimer.Interval = TimeSpan.FromSeconds(Math.Min(60, seconds));
        _creditsRefreshTimer.Start();
    }

    private void BuildLegacyRows(MolaGptStatus status)
    {
        _accountModels.Clear();
        _displayedCredits = null;
        _creditsRefreshTimer.Stop();
        PART_UsageEmpty.IsVisible = false;
        PART_CreditsPanel.IsVisible = false;
        PART_EstimateHint.IsVisible = false;
        PART_UsageTitle.Text = "今日使用情况";
        PART_UsageModelsExpander.Header = "各模型用量";
        PART_TotalRequestsLabel.Text = "总请求次数";
        PART_TotalTokensLabel.Text = "总 Tokens 用量";

        var totalRequests = 0;
        long totalTokens = 0;
        foreach (var (modelId, limit) in status.Limits.OrderBy(pair => pair.Value.DisplayName, StringComparer.CurrentCulture))
        {
            if (!limit.Enabled) continue;

            var used = status.Usage.GetValueOrDefault(modelId, 0);
            var usedTokens = status.TokensUsage.GetValueOrDefault(modelId, 0);
            totalRequests += used;
            totalTokens += usedTokens;
            status.ModelStatus.TryGetValue(modelId, out var modelStatus);

            var requestLimit = EffectiveLimit(limit.DailyRequests, modelStatus?.Remaining, used);
            var tokenLimit = EffectiveLimit(limit.DailyTokens, modelStatus?.RemainingTokens, usedTokens);
            var requestsUnlimited = status.Unlimited || limit.DailyRequests == -1 || modelStatus?.Remaining == -1;
            var tokensUnlimited = status.Unlimited || limit.DailyTokens is -1 or null || modelStatus?.RemainingTokens == -1;

            _accountModels.Add(new AccountModelRow
            {
                Name = limit.DisplayName,
                HasLegacyUsage = true,
                RequestsText = $"{used.ToString(CultureInfo.InvariantCulture)}/{(requestsUnlimited ? "无限制" : requestLimit.ToString(CultureInfo.InvariantCulture))}",
                RequestsRatio = requestsUnlimited || requestLimit <= 0 ? 0 : Math.Min(used / (double)requestLimit, 1),
                ShowRequestsBar = !requestsUnlimited && requestLimit > 0,
                TokensText = $"{FormatTokens(usedTokens)}/{(tokensUnlimited ? "无限制" : FormatTokens(tokenLimit))}",
                TokensRatio = tokensUnlimited || tokenLimit <= 0 ? 0 : Math.Min(usedTokens / (double)tokenLimit, 1),
                ShowTokensBar = !tokensUnlimited && tokenLimit > 0
            });
        }

        PART_TotalRequests.Text = totalRequests.ToString(CultureInfo.InvariantCulture);
        PART_TotalTokens.Text = FormatTokens(totalTokens);
        if (_accountModels.Count == 0) ShowModelsEmpty("当前账户没有可用模型配额");
    }

    private static int EffectiveLimit(int? declaredLimit, int? remaining, int used)
    {
        if (declaredLimit is -1 or null) return remaining is null ? 0 : Math.Max(0, remaining.Value + used);
        if (remaining is null) return declaredLimit.Value;
        return Math.Min(declaredLimit.Value, remaining.Value + used);
    }

    private static string FormatTokens(long value)
    {
        if (value < 1_000) return value.ToString(CultureInfo.InvariantCulture);
        if (value < 1_000_000) return (value / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "K";
        return (value / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + "M";
    }

    private async Task OpenAccountSecurityAsync()
    {
        if (_auth is null) return;
        try { CommunityLinks.TryOpenBrowser(await _auth.CreateAccountSecurityLinkAsync()); }
        catch (Exception) { PART_AccountDetail.Text = "暂时无法打开账户安全，请稍后重试。"; }
    }

    private async Task OpenApiKeysAsync()
    {
        if (_auth is null) return;
        // The key manager needs a full web session, which the handoff ticket mints.
        // Where the endpoint is not deployed yet the plain page still works after a
        // normal web sign-in, so it is the fallback rather than an error.
        try { CommunityLinks.TryOpenBrowser(await _auth.CreateApiKeysLinkAsync()); }
        catch (Exception) { CommunityLinks.TryOpenBrowser(MolaGptAuthService.ApiKeysUrl); }
    }

    private async Task OpenLibraryAsync()
    {
        if (_auth is null) return;
        var generation = _settings.AccountSessionGeneration;
        PART_AccountLibrary.IsEnabled = false;
        try
        {
            var link = await _auth.CreateLibraryLinkAsync();
            // A link minted for the previous account must not open after a switch.
            if (generation != _settings.AccountSessionGeneration) return;
            if (!CommunityLinks.TryOpenBrowser(link))
                PART_AccountDetail.Text = "无法打开浏览器，请稍后重试。";
        }
        catch (MolaGptAuthExpiredException)
        {
            if (generation == _settings.AccountSessionGeneration)
                PART_AccountDetail.Text = "登录已过期，请重新登录后再打开资料库。";
        }
        catch (Exception)
        {
            if (generation == _settings.AccountSessionGeneration)
                PART_AccountDetail.Text = "暂时无法打开资料库，请稍后重试。";
        }
        finally
        {
            PART_AccountLibrary.IsEnabled = true;
        }
    }

    private void UpdateAccountSecurityBanner(string? securityStatus)
    {
        var hasRestriction = !string.IsNullOrWhiteSpace(securityStatus);
        PART_AccountSecurityMessage.Text = hasRestriction ? securityStatus! : string.Empty;
        PART_AccountSecurityBanner.IsVisible = hasRestriction;
    }

    private void SetUsageLoading(bool loading)
    {
        if (!HasPageContent(PAGE_Account)) return;
        PART_UsageSkeleton.IsVisible = loading;
        PART_UsageMetrics.IsVisible = !loading;
        PART_UsageModelsExpander.IsVisible = !loading;
        if (loading) ShowUsageStatus(null);
    }

    private void ShowUsageStatus(string? message)
    {
        PART_UsageStatus.Text = message ?? string.Empty;
        PART_UsageStatus.IsVisible = message is not null;
    }

    /// <summary>The whole fetch failed: nothing on the card is current.</summary>
    private void ShowUsageEmpty(string? message)
    {
        _hasUsageData = false;
        _accountModels.Clear();
        _displayedCredits = null;
        _creditsRefreshTimer.Stop();
        PART_TotalRequests.Text = "—";
        PART_TotalTokens.Text = "—";
        PART_CreditsPanel.IsVisible = false;
        PART_EstimateHint.IsVisible = false;
        PART_UsageEmpty.IsVisible = false;
        ShowUsageStatus(message);
    }

    /// <summary>The fetch worked but lists no models.</summary>
    private void ShowModelsEmpty(string message)
    {
        _accountModels.Clear();
        PART_EstimateHint.IsVisible = false;
        PART_UsageEmpty.Text = message;
        PART_UsageEmpty.IsVisible = true;
    }

    private async void OnLogoutClick(object? sender, RoutedEventArgs e)
    {
        if (_auth is null) return;
        var generation = _auth.SessionGeneration;
        var cloudSyncEnabled = _settings.SyncConversations;
        var confirmed = await Confirm.AskAsync(
            this,
            "退出登录",
            cloudSyncEnabled
                ? "退出后将清除本机缓存的 MolaGPT Chat 聊天记录。"
                : "退出后将无法使用 MolaGPT 模型，本地聊天记录仍会保留。",
            "退出登录");
        if (!confirmed || generation != _auth.SessionGeneration) return;

        PART_Logout.IsEnabled = false;
        try
        {
            var revoked = await _auth.LogoutRemoteAsync();
            var session = _auth.ReadSession();
            if (session.IsLoggedIn) return;
            if (!revoked) _notifications?.Warning("会话撤销未确认", "撤销失败。");
            if (cloudSyncEnabled)
                _cloudSync?.CleanupLocalOfficialHistoryForLogout();
        }
        finally
        {
            PART_Logout.IsEnabled = true;
        }
    }
}

public sealed class AccountModelRow
{
    public string Name { get; init; } = string.Empty;
    public string PriceSymbol { get; init; } = string.Empty;
    public bool HasPriceSymbol { get; init; }
    public bool PriceIsSuccess { get; init; }
    public bool PriceIsWarning { get; init; }
    public bool PriceIsError { get; init; }
    public string PricingPeriod { get; init; } = string.Empty;
    public bool HasPricingPeriod => PricingPeriod.Length > 0;
    public string RightText { get; init; } = string.Empty;
    public bool HasRightText { get; init; }
    public bool RightIsSuccess { get; init; }
    public bool RightIsWarning { get; init; }
    public bool RightIsError { get; init; }
    public string Detail { get; init; } = string.Empty;
    public bool HasDetail => Detail.Length > 0;
    public double Opacity { get; init; } = 1;
    public bool HasLegacyUsage { get; init; }
    public string RequestsText { get; init; } = string.Empty;
    public double RequestsRatio { get; init; }
    public bool ShowRequestsBar { get; init; }
    public string TokensText { get; init; } = string.Empty;
    public double TokensRatio { get; init; }
    public bool ShowTokensBar { get; init; }
}
