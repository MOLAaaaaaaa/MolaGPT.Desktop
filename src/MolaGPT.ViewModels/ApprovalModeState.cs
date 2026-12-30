using DiagnosticLog = MolaGPT.Desktop.Services.DiagnosticLog;
using CommunityToolkit.Mvvm.ComponentModel;
using MolaGPT.Core.Chat.Tools;

namespace MolaGPT.ViewModels;

/// <summary>
/// The active mode for this run. Changing it leaves the startup preference intact.
///
/// Written on the UI thread, read from tool threads on every call.
/// </summary>
public sealed class ApprovalModeState : ObservableObject, IApprovalModeSource
{
    public const ToolPermissionMode Default = ToolPermissionMode.AutoReview;

    private int _mode = (int)Default;

    public ToolPermissionMode Mode
    {
        get => (ToolPermissionMode)Volatile.Read(ref _mode);
        set
        {
            if (Mode == value) return;
            Volatile.Write(ref _mode, (int)value);
            DiagnosticLog.Write("approval", $"mode={value}");
            OnPropertyChanged();
        }
    }

    ToolPermissionMode IApprovalModeSource.Current => Mode;
}
