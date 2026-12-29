using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public partial class AgentApprovalCard : UserControl
{
    private AgentApprovalCardViewModel? _card;

    public AgentApprovalCard()
    {
        InitializeComponent();
        if (PART_Mode.Flyout is MenuFlyout menu)
            menu.Opening += (_, _) =>
            {
                if (this.FindAncestorOfType<ComposerView>()?.DataContext is not ComposerViewModel vm) return;
                foreach (var item in menu.Items.OfType<MenuItem>())
                    item.IsEnabled = item.Tag switch
                    {
                        "FullAccess" => vm.IsFullAccessSelectable,
                        "AutoReview" => vm.IsAutoReviewSelectable,
                        _ => true
                    };
            };
        PART_Note.AddHandler(KeyDownEvent, OnNoteKey, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) =>
        {
            if (_card is not null) _card.PropertyChanged -= OnCardChanged;
            _card = DataContext as AgentApprovalCardViewModel;
            if (_card is not null) _card.PropertyChanged += OnCardChanged;
        };
    }

    /// <summary>The composer asks before it grants full access.</summary>
    public event Action<ToolPermissionMode>? ModePicked;

    private void OnPickMode(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string tag } && Enum.TryParse<ToolPermissionMode>(tag, out var mode)) ModePicked?.Invoke(mode);
    }

    private void OnNoteKey(object? sender, KeyEventArgs e)
    {
        if (_card is not { } card) return;
        if (e.Key == Key.Escape) card.IsNoteOpen = false;
        else if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.None or KeyModifiers.Control } && card.SendNoteCommand.CanExecute(null))
            card.SendNoteCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    private void OnCardChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)) PART_Body.Offset = default;
        if (e.PropertyName == nameof(AgentApprovalCardViewModel.IsNoteOpen) && _card!.IsNoteOpen)
            Dispatcher.UIThread.Post(() => PART_Note.Focus(), DispatcherPriority.Loaded);
    }
}
