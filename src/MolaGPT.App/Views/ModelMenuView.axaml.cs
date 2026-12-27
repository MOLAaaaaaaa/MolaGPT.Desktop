using Avalonia.Controls;
using Avalonia.Threading;
using MolaGPT.Core.Chat;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

/// <summary>The content of the composer's model menu.</summary>
public partial class ModelMenuView : UserControl
{
    private ProviderRegistry _registry = null!;
    private MainViewModel _main = null!;

    /// <summary>Whether the list is showing the far side of the Chat ↔ local-agent
    /// boundary instead of the current side. Reset on every open: picking a model
    /// over there costs the current conversation, so getting there should take a
    /// deliberate click.</summary>
    private bool _showingOtherSide;

    public ModelMenuView()
    {
        InitializeComponent();
        PART_ModelSearch.TextChanged += (_, _) => Rebuild();
        PART_ModelList.SelectionChanged += OnModelPicked;
        PART_OtherModes.Click += (_, _) => SwapSide();
    }

    /// <summary>A model was chosen. The argument names the side a new conversation was
    /// opened on, or is null when the current one goes on.</summary>
    public event Action<string?>? Picked;

    public void Attach(ProviderRegistry registry, MainViewModel main)
    {
        _registry = registry;
        _main = main;
    }

    /// <summary>
    /// The list is rebuilt each time the menu opens rather than kept live:
    /// providers change when a key is added or a sidecar starts, and a stale
    /// picker is worse than a rebuild that costs a few hundred rows.
    /// </summary>
    public void Open()
    {
        _showingOtherSide = false;
        PART_ModelSearch.Text = string.Empty;
        Rebuild();
        Dispatcher.UIThread.Post(() => PART_ModelSearch.Focus());
    }

    private void Rebuild()
    {
        // Selection is cleared first: assigning a fresh list raises
        // SelectionChanged for the removal, and without the guard that reads as
        // the user picking a row.
        PART_ModelList.SelectedItem = null;
        var list = ModelSelectorRow.Build(
            _registry, _main.Chat, PART_ModelSearch.Text, _showingOtherSide, _main.Composer.SlidesAllowedModels);
        PART_ModelList.ItemsSource = list.Rows;

        PART_CrossModeNotice.IsVisible = list.NoticeText is not null;
        PART_CrossModeNoticeText.Text = list.NoticeText ?? string.Empty;

        PART_OtherModes.IsVisible = list.FooterTitle is not null;
        PART_OtherModesTitle.Text = list.FooterTitle ?? string.Empty;
        PART_OtherModesBack.IsVisible = _showingOtherSide;
        PART_OtherModesGo.IsVisible = !_showingOtherSide;
    }

    private void SwapSide()
    {
        _showingOtherSide = !_showingOtherSide;
        Rebuild();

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
        if (PART_ModelList.SelectedItem is not ModelSelectorRow row) return;
        if (row.Provider is null || row.Model is null || row.IsSlidesUnsupported)
        {
            // Headers, hints, and PPT-incompatible rows are in the same list;
            // clicking one must not leave it looking selected.
            PART_ModelList.SelectedItem = null;
            return;
        }

        if (!_main.TrySelectChatModel(row.Provider.Id, row.Model.Id, out var startedDraft)) return;
        Picked?.Invoke(startedDraft ? ModelSelectorRow.SideLabel(row.Provider.ToAppMode()) : null);
    }
}
