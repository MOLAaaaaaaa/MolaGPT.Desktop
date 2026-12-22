using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public partial class UserQuestionCard : UserControl
{
    private TopLevel? _host;
    private UserQuestionCardViewModel? _card;

    public UserQuestionCard()
    {
        InitializeComponent();
        PART_Footer.SizeChanged += (_, e) =>
        {
            // Canvas/sidebar layouts can leave too little room for both action groups.
            var compact = e.NewSize.Width < 440;
            Grid.SetRow(PART_Policy, compact ? 1 : 0);
            Grid.SetColumn(PART_Policy, compact ? 0 : 3);
            Grid.SetColumnSpan(PART_Policy, compact ? 6 : 1);
            PART_Policy.Margin = compact ? new Thickness(0, 3, 0, 0) : new Thickness(12, 0, 0, 0);

            var narrow = e.NewSize.Width < 350;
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
            PART_Body.Offset = default;
    }

    private void OnHostSizeChanged(object? sender, SizeChangedEventArgs e) => SetBodyLimit(e.NewSize.Height);

    private void SetBodyLimit(double height) => PART_Body.MaxHeight = Math.Clamp(height - 424, 110, 268);
}
