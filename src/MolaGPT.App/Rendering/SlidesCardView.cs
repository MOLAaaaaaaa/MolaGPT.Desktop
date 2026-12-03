using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MolaGPT.App.Rendering.Canvas;
using MolaGPT.App.Views;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Rendering;

/// <summary>
/// Inline card for a generated or edited presentation, matching the visual language
/// of <see cref="ArtifactFenceView"/> so slides remain accessible even after thinking
/// and tool timelines collapse.
/// </summary>
public sealed class SlidesCardView : UserControl
{
    public static readonly StyledProperty<SlidesCardRow?> RowProperty =
        AvaloniaProperty.Register<SlidesCardView, SlidesCardRow?>(nameof(Row));

    private readonly TextBlock _title;
    private readonly TextBlock _meta;
    private SlidesCardRow? _subscribedRow;
    private SlidesEditorService? _subscribedService;

    public SlidesCardView()
    {
        var glyph = new TextBlock
        {
            Classes = { "icon" },
            Text = "\uE786",
            FontSize = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brushes.Gray,
        };
        glyph.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Brush.Text.Secondary"));

        _title = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        _meta = new TextBlock
        {
            Classes = { "muted" },
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var download = new Button
        {
            Classes = { "inlineaction" },
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            Content = new TextBlock
            {
                Classes = { "icon" },
                Text = "\uE896",
                FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        ToolTip.SetTip(download, "下载 PPTX");
        Avalonia.Automation.AutomationProperties.SetName(download, "下载 PPTX");
        download.Click += (_, e) =>
        {
            e.Handled = true;
            if (Row is { } row)
                this.FindAncestorOfType<TranscriptView>()?.RequestDownloadSlides(row);
        };

        var open = new Button
        {
            Classes = { "artifactprimaryaction" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new TextBlock { Classes = { "icon" }, Text = "\uE8A7", FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = "打开演示文稿", FontSize = 12, VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        Avalonia.Automation.AutomationProperties.SetName(open, "打开演示文稿");
        open.Click += (_, e) =>
        {
            e.Handled = true;
            if (Row is { } row)
                this.FindAncestorOfType<TranscriptView>()?.RequestOpenSlides(row);
        };

        var text = new StackPanel { Margin = new Thickness(10, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(_title);
        text.Children.Add(_meta);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(download);
        actions.Children.Add(open);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var icon = new Border { Classes = { "artifactchipicon" }, Child = glyph };
        grid.Children.Add(icon);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        Content = new Border { Classes = { "artifactchip" }, Child = grid };
    }

    public SlidesCardRow? Row
    {
        get => GetValue(RowProperty);
        set => SetValue(RowProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != RowProperty) return;
        BindRow(Row);
        Refresh();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        BindRow(Row);
        SubscribeService();
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        BindRow(null);
        UnsubscribeService();
    }

    private void BindRow(SlidesCardRow? next)
    {
        if (ReferenceEquals(_subscribedRow, next)) return;
        if (_subscribedRow is not null) _subscribedRow.PropertyChanged -= OnRowChanged;
        _subscribedRow = next;
        if (_subscribedRow is not null) _subscribedRow.PropertyChanged += OnRowChanged;
    }

    private void SubscribeService()
    {
        if (_subscribedService is not null) return;
        if (Application.Current?.Resources["SlidesEditorService"] is not SlidesEditorService service) return;
        _subscribedService = service;
        service.SummaryUpdated += OnSummaryUpdated;
        if (Row is { } row && service.TryGetSummary(row.SlidesId, out var summary))
            row.ApplySummary(summary);
    }

    private void UnsubscribeService()
    {
        if (_subscribedService is null) return;
        _subscribedService.SummaryUpdated -= OnSummaryUpdated;
        _subscribedService = null;
    }

    private void OnSummaryUpdated(object? sender, SlidesPresentationSummary summary)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Row is { } row && string.Equals(row.SlidesId, summary.Id, StringComparison.Ordinal))
                row.ApplySummary(summary);
        });
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (Row is not { } row) return;
        _title.Text = row.DisplayTitle;
        ToolTip.SetTip(_title, row.DisplayTitle);
        _meta.Text = row.MetaText;
    }
}
