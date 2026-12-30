using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using MolaGPT.App.Rendering;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public readonly record struct WorkbenchHeaderState(bool IsGallery, int CurrentCount, int GalleryCount, bool ShowNewTask);

public partial class ChatHeader : UserControl
{
    private MainViewModel? _main;
    private readonly SlidingSegmentThumb _workbenchTabThumb;

    public ChatHeader()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Classes.Set("compact", e.NewSize.Width < 720);
        _workbenchTabThumb = new SlidingSegmentThumb(
            PART_WorkbenchTabThumb,
            () => PART_WorkbenchCurrentTab.Classes.Contains("active") ? PART_WorkbenchCurrentTab
                : PART_WorkbenchGalleryTab.Classes.Contains("active") ? PART_WorkbenchGalleryTab : null,
            PART_WorkbenchCurrentTab, PART_WorkbenchGalleryTab);
        PART_ExpandSidebar.Click += (_, _) => ExpandSidebarRequested?.Invoke(this, EventArgs.Empty);
        PART_NewConversation.Click += (_, _) => NewConversationRequested?.Invoke(this, EventArgs.Empty);
        PART_WorkbenchCurrentTab.Click += (_, _) => WorkbenchTabRequested?.Invoke(this, false);
        PART_WorkbenchGalleryTab.Click += (_, _) => WorkbenchTabRequested?.Invoke(this, true);
        PART_WorkbenchNewTask.Click += (_, _) => WorkbenchNewTaskRequested?.Invoke(this, EventArgs.Empty);
        PART_WorkbenchManageServices.Click += (_, _) =>
        {
            PART_WorkbenchSelector.Flyout?.Hide();
            WorkbenchSettingsRequested?.Invoke(this, EventArgs.Empty);
        };

        PART_WorkbenchSearch.TextChanged += (_, _) => RebuildWorkbenchModels();
        PART_WorkbenchModels.SelectionChanged += OnWorkbenchModelPicked;

        PART_WorkbenchSelector.Flyout!.Opened += (_, _) =>
        {
            PART_WorkbenchSearch.Text = string.Empty;
            RebuildWorkbenchModels();
            Dispatcher.UIThread.Post(() => PART_WorkbenchSearch.Focus());
        };
    }

    internal Button ModelSelector => PART_ModelSelector;

    public event EventHandler? RemoveWorktreeRequested;
    private void OnRemoveWorktree(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        RemoveWorktreeRequested?.Invoke(this, EventArgs.Empty);

    public event EventHandler? ExpandSidebarRequested;

    public event EventHandler? NewConversationRequested;

    public event EventHandler<bool>? WorkbenchTabRequested;

    public event EventHandler? WorkbenchNewTaskRequested;

    public event EventHandler? WorkbenchSettingsRequested;

    public void AttachMain(MainViewModel main)
    {
        if (_main is not null)
        {
            _main.PropertyChanged -= OnMainPropertyChanged;
            _main.Chat.PropertyChanged -= OnChatPropertyChanged;
            _main.Settings.PropertyChanged -= OnSettingsPropertyChanged;
        }

        _main = main;
        DataContext = main;
        _main.PropertyChanged += OnMainPropertyChanged;
        _main.Chat.PropertyChanged += OnChatPropertyChanged;
        _main.Settings.PropertyChanged += OnSettingsPropertyChanged;
        SyncSecondaryUi();
    }

    /// <summary>Shows the sidebar shortcuts only while the sidebar is collapsed.</summary>
    public void SetSidebarCollapsed(bool collapsed)
    {
        PART_ExpandSidebar.IsVisible = collapsed;
        PART_NewConversation.IsVisible = collapsed;
    }

    public void RefreshSecondaryUi() => SyncSecondaryUi();

    public void UpdateWorkbenchHeader(WorkbenchHeaderState state)
    {
        PART_WorkbenchCurrentTab.Classes.Set("active", !state.IsGallery);
        PART_WorkbenchGalleryTab.Classes.Set("active", state.IsGallery);
        PART_WorkbenchCurrentCount.Text = state.CurrentCount.ToString();
        PART_WorkbenchGalleryCount.Text = state.GalleryCount.ToString();
        PART_WorkbenchNewTask.IsVisible = state.ShowNewTask;
        _workbenchTabThumb.Sync();
    }

    private void RebuildWorkbenchModels()
    {
        if (_main is null)
        {
            PART_WorkbenchModels.ItemsSource = null;
            return;
        }

        var query = PART_WorkbenchSearch.Text?.Trim();
        PART_WorkbenchModels.SelectedItem = null;
        PART_WorkbenchModels.ItemsSource = _main.Settings.ImageGenerationProviderModels
            .Where(option => string.IsNullOrWhiteSpace(query)
                || option.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                || option.ModelId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || option.ProviderId.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private void OnWorkbenchModelPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (_main is null) return;
        if (PART_WorkbenchModels.SelectedItem is not ImageGenerationProviderModelOption option) return;

        _main.Settings.WorkbenchImageGenerationProviderId = option.ProviderId;
        _main.Settings.WorkbenchImageGenerationModelId = option.ModelId;
        SyncSecondaryUi();
        PART_WorkbenchSelector.Flyout?.Hide();
    }

    private void OnMainPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.CloudSyncStatusKind)
            or nameof(MainViewModel.IsImageWorkbenchVisible)
            or nameof(MainViewModel.ConversationSystemPromptVisible))
        {
            SyncSecondaryUi();
            if (e.PropertyName == nameof(MainViewModel.IsImageWorkbenchVisible) && _main?.IsImageWorkbenchVisible == true)
                Dispatcher.UIThread.Post(_workbenchTabThumb.Sync, DispatcherPriority.Loaded);
        }
    }

    private void OnChatPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChatViewModel.ConversationSystemPrompt))
            SyncSecondaryUi();
    }

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.WorkbenchImageGenerationProviderId)
            or nameof(SettingsViewModel.WorkbenchImageGenerationModelId))
        {
            SyncSecondaryUi();
        }
    }

    private void SyncSecondaryUi()
    {
        if (_main is null) return;

        PART_SystemPromptDot.IsVisible = !string.IsNullOrWhiteSpace(_main.Chat.ConversationSystemPrompt);
        PART_WorkbenchModelLabel.Text = _main.Settings.SelectedWorkbenchImageGenerationModel?.Label
            ?? (string.IsNullOrWhiteSpace(_main.Settings.WorkbenchImageGenerationModelId)
                ? "未配置图像模型"
                : _main.Settings.WorkbenchImageGenerationModelId);

        var brushKey = _main.CloudSyncStatusKind switch
        {
            "Syncing" => "Brush.Primary",
            "Success" => "Brush.Success",
            "Error" => "Brush.Warning",
            _ => "Brush.Text.Muted"
        };
        if (this.TryFindResource(brushKey, ActualThemeVariant, out var value) && value is IBrush brush)
            PART_CloudDot.Fill = brush;
    }
}
