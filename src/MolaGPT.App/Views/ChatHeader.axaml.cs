using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using MolaGPT.App.Rendering;
using MolaGPT.Core.Chat;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public readonly record struct WorkbenchHeaderState(bool IsGallery, int CurrentCount, int GalleryCount, bool ShowNewTask);

public partial class ChatHeader : UserControl
{
    private ProviderRegistry? _registry;
    private MainViewModel? _main;
    private readonly SlidingSegmentThumb _workbenchTabThumb;

    /// <summary>Whether the list is showing the far side of the Chat ↔ local-agent
    /// boundary instead of the current side. Reset on every open: picking a model
    /// over there costs the current conversation, so getting there should take a
    /// deliberate click.</summary>
    private bool _showingOtherSide;

    public ChatHeader()
    {
        InitializeComponent();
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

        PART_ModelSearch.TextChanged += (_, _) => RebuildModelList();
        PART_ModelList.SelectionChanged += OnModelPicked;
        PART_OtherModes.Click += (_, _) => SwapModelSide();
        PART_WorkbenchSearch.TextChanged += (_, _) => RebuildWorkbenchModels();
        PART_WorkbenchModels.SelectionChanged += OnWorkbenchModelPicked;

        // The list is rebuilt each time the flyout opens rather than kept live:
        // providers change when a key is added or a sidecar starts, and a stale
        // picker is worse than a rebuild that costs a few hundred rows.
        if (FlyoutBase.GetAttachedFlyout(PART_ModelSelector) is { } flyout)
            flyout.Opened += (_, _) => OnFlyoutOpened();
        else
            PART_ModelSelector.Flyout!.Opened += (_, _) => OnFlyoutOpened();

        PART_WorkbenchSelector.Flyout!.Opened += (_, _) =>
        {
            PART_WorkbenchSearch.Text = string.Empty;
            RebuildWorkbenchModels();
            Dispatcher.UIThread.Post(() => PART_WorkbenchSearch.Focus());
        };
    }

    public event EventHandler? ExpandSidebarRequested;

    public event EventHandler? NewConversationRequested;

    public event EventHandler<bool>? WorkbenchTabRequested;

    public event EventHandler? WorkbenchNewTaskRequested;

    public event EventHandler? WorkbenchSettingsRequested;

    /// <summary>Raised when choosing a model opened a new conversation.</summary>
    public event EventHandler<AppMode>? ModeBoundaryCrossed;

    /// <summary>Supplied by the shell; the header does not resolve services itself.</summary>
    public void AttachProviders(ProviderRegistry registry) => _registry = registry;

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

    /// <summary>Opens the picker from elsewhere — the recoverable-error banner's
    /// "换个模型" button routes here rather than carrying its own copy of the list.</summary>
    public void OpenModelSelector() => PART_ModelSelector.Flyout?.ShowAt(PART_ModelSelector);

    /// <summary>Shows the sidebar shortcuts only while the sidebar is collapsed.</summary>
    public void SetSidebarCollapsed(bool collapsed)
    {
        PART_ExpandSidebar.IsVisible = collapsed;
        PART_NewConversation.IsVisible = collapsed;
    }

    public void SetModeLabel(string? label) =>
        PART_ModeLabel.Text = string.IsNullOrEmpty(label) ? string.Empty : "  " + label;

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

    private void OnFlyoutOpened()
    {
        _showingOtherSide = false;
        PART_ModelSearch.Text = string.Empty;
        RebuildModelList();
        Dispatcher.UIThread.Post(() => PART_ModelSearch.Focus());
    }

    private void RebuildModelList()
    {
        if (_registry is null || Chat is not { } chat)
        {
            PART_ModelList.ItemsSource = null;
            PART_CrossModeNotice.IsVisible = false;
            PART_OtherModes.IsVisible = false;
            return;
        }

        // Selection is cleared first: assigning a fresh list raises
        // SelectionChanged for the removal, and without the guard that reads as
        // the user picking a row.
        PART_ModelList.SelectedItem = null;
        var list = ModelSelectorRow.Build(
            _registry, chat, PART_ModelSearch.Text, _showingOtherSide, _main?.Composer.SlidesAllowedModels);
        PART_ModelList.ItemsSource = list.Rows;

        PART_CrossModeNotice.IsVisible = list.NoticeText is not null;
        PART_CrossModeNoticeText.Text = list.NoticeText ?? string.Empty;

        PART_OtherModes.IsVisible = list.FooterTitle is not null;
        PART_OtherModesTitle.Text = list.FooterTitle ?? string.Empty;
        PART_OtherModesBack.IsVisible = _showingOtherSide;
        PART_OtherModesGo.IsVisible = !_showingOtherSide;
    }

    private void SwapModelSide()
    {
        _showingOtherSide = !_showingOtherSide;
        RebuildModelList();

        // A different set of models, not a longer one — start it at the top
        // instead of wherever the side we just left happened to be scrolled to.
        // Deferred because the containers do not exist until layout has run.
        Dispatcher.UIThread.Post(() =>
        {
            if (PART_ModelList.ItemCount > 0) PART_ModelList.ScrollIntoView(0);
        }, DispatcherPriority.Loaded);
    }

    private void OnModelPicked(object? sender, SelectionChangedEventArgs e)
    {
        if (_main is not { } main) return;
        if (PART_ModelList.SelectedItem is not ModelSelectorRow row) return;
        if (row.Provider is null || row.Model is null || row.IsSlidesUnsupported)
        {
            // Headers, hints, and PPT-incompatible rows are in the same list;
            // clicking one must not leave it looking selected.
            PART_ModelList.SelectedItem = null;
            return;
        }

        if (!main.TrySelectChatModel(row.Provider.Id, row.Model.Id, out var startedDraft)) return;
        if (startedDraft) ModeBoundaryCrossed?.Invoke(this, row.Provider.ToAppMode());
        PART_ModelSelector.Flyout?.Hide();
    }

    private ChatViewModel? Chat => _main?.Chat ?? DataContext as ChatViewModel;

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
