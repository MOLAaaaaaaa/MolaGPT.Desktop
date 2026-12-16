using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Chat.Tools.ComputerUse;
using MolaGPT.Desktop.Services;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

/// <summary>
/// Live installation, health-probe, and uninstall controller for the
/// "设置 → 计算机使用" page. Uses <see cref="NotificationCenter"/> with the
/// single key <c>computer-use</c> for download/install/uninstall events while
/// keeping persistent status inline on the settings card.
/// </summary>
public sealed partial class ComputerUseStatusViewModel : ObservableObject
{
    public const string NotificationKey = "computer-use";

    private readonly ComputerUseRuntimeManager _manager;
    private readonly ComputerUseRuntime _runtime;
    private readonly SettingsViewModel _settings;
    private readonly NotificationCenter _notifications;
    private readonly IToolGrantStore _grants;
    private readonly Func<DateTimeOffset> _now;
    private CancellationTokenSource? _installCts;

    public ComputerUseStatusViewModel(
        ComputerUseRuntimeManager manager,
        ComputerUseRuntime runtime,
        SettingsViewModel settings,
        NotificationCenter notifications,
        IToolGrantStore grants,
        Func<DateTimeOffset>? now = null)
    {
        _manager = manager;
        _runtime = runtime;
        _settings = settings;
        _notifications = notifications;
        _grants = grants;
        _now = now ?? (() => DateTimeOffset.Now);
        Refresh();
    }

    [ObservableProperty] private string _statusTitle = "未安装";
    [ObservableProperty] private string _statusDetail = string.Empty;
    [ObservableProperty] private string _lastCheckedText = string.Empty;
    [ObservableProperty] private bool _isOk;
    [ObservableProperty] private bool _isWarn;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private bool _isInstalled;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isInstalling;
    [ObservableProperty] private double _progressFraction;

    public bool CanInstall => !IsInstalled && !IsBusy;
    public bool CanProbe => IsInstalled && !IsBusy;
    public bool CanUninstall => IsInstalled && !IsBusy;
    public bool CanToggleEnabled => IsInstalled && !IsInstalling;

    partial void OnIsInstalledChanged(bool value) => RaiseButtonStates();
    partial void OnIsBusyChanged(bool value) => RaiseButtonStates();
    partial void OnIsInstallingChanged(bool value) => RaiseButtonStates();

    private void RaiseButtonStates()
    {
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanProbe));
        OnPropertyChanged(nameof(CanUninstall));
        OnPropertyChanged(nameof(CanToggleEnabled));
    }

    public void Refresh()
    {
        if (IsBusy) return;
        var installed = _manager.GetInstalled();
        IsInstalled = installed is not null;
        if (installed is null)
        {
            SetTone(ok: false, warn: false, error: false);
            StatusTitle = "未安装";
            StatusDetail = $"版本 {ComputerUseRuntimeManager.PinnedVersion}";
            LastCheckedText = string.Empty;
            if (_settings.ComputerUseEnabled)
                _settings.ComputerUseEnabled = false;
            return;
        }

        if (_settings.ComputerUseEnabled)
            SetTone(ok: true);
        else
            SetTone(warn: true);
        StatusTitle = _settings.ComputerUseEnabled ? "已启用" : "已安装（未启用）";
        StatusDetail = $"版本 {installed.Version}";
    }

    [RelayCommand]
    public async Task InstallAndEnableAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        IsInstalling = true;
        ProgressFraction = 0;
        SetTone(warn: true);
        StatusTitle = "正在连接下载源";
        StatusDetail = $"版本 {ComputerUseRuntimeManager.PinnedVersion}";

        _installCts?.Dispose();
        _installCts = new CancellationTokenSource();
        var ct = _installCts.Token;

        try
        {
            var progress = new Progress<SandboxProgress>(p =>
            {
                if (!IsInstalling || ct.IsCancellationRequested) return;
                ProgressFraction = p.Fraction;
                StatusTitle = p.Stage == "download" ? "正在下载" : p.Message;
                var size = p.Stage == "download" ? $" · {p.Message}" : "";
                StatusDetail = $"版本 {ComputerUseRuntimeManager.PinnedVersion}{size} · {p.Fraction:0%}";
            });

            var installed = await _manager.DownloadAndInstallAsync(
                probe: async (candidate, probeCt) =>
                {
                    var probeResult = await _runtime
                        .ProbeAsync(candidate.DriverExecutablePath, candidate.IsolatedHomeDirectory, probeCt)
                        .ConfigureAwait(false);
                    if (!probeResult.Success)
                        throw new InvalidOperationException("驱动安装自检失败：" + (probeResult.Error ?? "未知错误"));
                },
                progress: progress,
                ct: ct).ConfigureAwait(true);

            IsInstalled = true;
            _settings.ComputerUseEnabled = true;
            Stamp();
            SetTone(ok: true);
            StatusTitle = "已启用";
            StatusDetail = $"版本 {installed.Version}";
            _notifications.Success("计算机使用已启用", key: NotificationKey);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _notifications.Info("已取消下载计算机使用驱动", key: NotificationKey);
            IsBusy = false;
            IsInstalling = false;
            Refresh();
            return;
        }
        catch (Exception ex)
        {
            SetTone(error: true);
            StatusTitle = "安装失败";
            StatusDetail = ex is OperationCanceledException ? "下载超时，请重试。" : ex.Message;
            _notifications.Error("计算机使用驱动安装失败", StatusDetail, key: NotificationKey);
        }
        finally
        {
            IsInstalling = false;
            IsBusy = false;
            _installCts?.Dispose();
            _installCts = null;
        }
    }

    [RelayCommand]
    public void CancelInstall()
    {
        try { _installCts?.Cancel(); }
        catch { }
    }

    [RelayCommand]
    public async Task ProbeAsync()
    {
        if (IsBusy) return;
        var installed = _manager.GetInstalled();
        if (installed is null)
        {
            Refresh();
            return;
        }

        IsBusy = true;
        SetTone(warn: true);
        StatusTitle = "检测中";
        StatusDetail = "正在检查驱动状态…";
        try
        {
            var result = await _runtime
                .ProbeAsync(installed.DriverExecutablePath, _manager.IsolatedHomeDirectory, CancellationToken.None)
                .ConfigureAwait(true);
            Stamp();
            if (result.Success)
            {
                SetTone(ok: true);
                StatusTitle = _settings.ComputerUseEnabled ? "检测正常" : "检测正常（未启用）";
                StatusDetail = $"版本 {installed.Version}";
            }
            else
            {
                SetTone(error: true);
                StatusTitle = "检测异常";
                StatusDetail = result.Error ?? "驱动自检未通过，可尝试卸载后重新下载。";
            }
        }
        catch (Exception ex)
        {
            Stamp();
            SetTone(error: true);
            StatusTitle = "检测异常";
            StatusDetail = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task UninstallAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        SetTone(warn: true);
        StatusTitle = "正在卸载";
        StatusDetail = "正在停止驱动进程并清理本地驱动文件…";
        try
        {
            _settings.ComputerUseEnabled = false;
            _grants.RevokeSessionGrantsByPrefix(ComputerUseOptions.GrantPrefix);
            await _manager.UninstallAsync(() => _runtime.StopAsync()).ConfigureAwait(true);
            _notifications.Info("已卸载计算机使用驱动", "已清理本地驱动与隔离目录", key: NotificationKey);
        }
        catch (Exception ex)
        {
            SetTone(error: true);
            StatusTitle = "卸载失败";
            StatusDetail = ex.Message;
            _notifications.Error("卸载计算机使用驱动失败", ex.Message, key: NotificationKey);
            return;
        }
        finally
        {
            IsBusy = false;
        }

        Refresh();
    }

    private void SetTone(bool ok = false, bool warn = false, bool error = false)
    {
        IsOk = ok;
        IsWarn = warn;
        IsError = error;
    }

    private void Stamp() => LastCheckedText = $"最近检测 {_now():HH:mm:ss}";
}
