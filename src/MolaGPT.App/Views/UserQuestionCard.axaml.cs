using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Interactivity;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public partial class UserQuestionCard : UserControl
{
    private TopLevel? _host;
    private UserQuestionCardViewModel? _card;

    public UserQuestionCard()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, HandleAnswerKey, RoutingStrategies.Tunnel);
        PART_Footer.SizeChanged += (_, e) =>
        {
            // Canvas/sidebar layouts can leave too little room for both action groups.
            var narrow = e.NewSize.Width < 344;
            Grid.SetRow(PART_Navigation, narrow ? 1 : 0);
            Grid.SetColumn(PART_Navigation, narrow ? 0 : 1);
            Grid.SetColumnSpan(PART_Navigation, narrow ? 2 : 1);
        };
        PART_Other.Click += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!PART_Custom.IsEffectivelyVisible) return;
            PART_Custom.Focus();
            PART_Custom.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    internal void FocusAnswer()
    {
        if (PART_Custom.IsEffectivelyVisible) PART_Custom.Focus();
        else Focus();
    }

    private void HandleAnswerKey(object? sender, KeyEventArgs e)
    {
        if (_card is not { IsInteractionEnabled: true } card || e.Handled) return;
        var typing = PART_Custom.IsKeyboardFocusWithin;
        if (e.Key == Key.Enter && (e.KeyModifiers == KeyModifiers.Control ||
            (!typing && e.KeyModifiers == KeyModifiers.None && (e.Source == this || e.Source is RadioButton or CheckBox))))
        {
            System.Windows.Input.ICommand command = card.IsLastQuestion ? card.SubmitCommand : card.NextCommand;
            if (command.CanExecute(null)) command.Execute(null);
            e.Handled = true;
        }
        else if (!typing && e.KeyModifiers == KeyModifiers.None)
        {
            if (e.Key is Key.Left or Key.Right)
            {
                var turn = e.Key == Key.Left ? card.PreviousCommand : card.NextCommand;
                if (turn.CanExecute(null)) turn.Execute(null);
                e.Handled = true;
                return;
            }
            var index = e.Key switch
            {
                >= Key.D1 and <= Key.D9 => e.Key - Key.D1,
                >= Key.NumPad1 and <= Key.NumPad9 => e.Key - Key.NumPad1,
                _ => -1
            };
            if (index >= 0 && index < card.Options.Count)
            {
                var option = card.Options[index];
                option.IsSelected = !card.IsCurrentMultiSelect || !option.IsSelected;
                Focus();
                e.Handled = true;
            }
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _host = TopLevel.GetTopLevel(this);
        if (_host is not null)
        {
            _host.SizeChanged += OnHostSizeChanged;
            SetBodyLimit(_host.Bounds.Height);
        }
        BindCard(DataContext as UserQuestionCardViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_host is not null) _host.SizeChanged -= OnHostSizeChanged;
        _host = null;
        BindCard(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_host is not null) BindCard(DataContext as UserQuestionCardViewModel);
    }

    private void BindCard(UserQuestionCardViewModel? card)
    {
        if (_card is not null) _card.PropertyChanged -= OnCardChanged;
        _card = card;
        if (_card is not null) _card.PropertyChanged += OnCardChanged;
    }

    private void OnCardChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UserQuestionCardViewModel.ProgressText) or nameof(UserQuestionCardViewModel.QuestionText))
        {
            PART_Body.Offset = default;
            if (IsKeyboardFocusWithin)
                Dispatcher.UIThread.Post(FocusAnswer, DispatcherPriority.Loaded);
        }
    }

    private void OnHostSizeChanged(object? sender, SizeChangedEventArgs e) => SetBodyLimit(e.NewSize.Height);

    private void SetBodyLimit(double height) => PART_Body.MaxHeight = Math.Clamp(height * 0.45, 138, 368);
}
