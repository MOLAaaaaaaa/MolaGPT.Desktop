using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using MolaGPT.Presentation;

namespace MolaGPT.App.Rendering;

/// <summary>Block Markdown for the canvas and completed subagent reports.</summary>
public sealed class MarkdownDocumentView : StackPanel
{
    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownDocumentView, string?>(nameof(Markdown));

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public MarkdownDocumentView() => Spacing = 9;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != MarkdownProperty) return;
        Children.Clear();
        if (Markdown is not { Length: > 0 } source) return;
        foreach (var block in MessageDocumentParser.Parse(source).Blocks)
        {
            Control? control = block switch
            {
                ParagraphBlock paragraph => new MarkdownTextBlock { Markdown = paragraph.Markdown, Classes = { "prose" } },
                HeadingBlock heading => new MarkdownTextBlock
                {
                    Markdown = heading.Markdown,
                    Classes = { "heading" },
                    FontSize = heading.Level switch { 1 => 22, 2 => 19, 3 => 16.5, _ => 15 },
                    FontWeight = FontWeight.SemiBold,
                    Margin = new Thickness(0, heading.Level <= 2 ? 12 : 6, 0, 2),
                },
                CodeBlock code => new Border
                {
                    Classes = { "codepanel" },
                    Child = new ScrollViewer
                    {
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = new CodeTextBlock { Language = code.Language, Code = code.Code, Classes = { "code" }, Margin = new Thickness(12) },
                    },
                },
                QuoteBlock quote => new Border
                {
                    Classes = { "artifactquote" },
                    Child = new MarkdownTextBlock { Markdown = quote.Markdown, Classes = { "prose" } },
                },
                ListBlock list => new MarkdownListView { Block = list },
                TableBlock table => new Border
                {
                    Classes = { "reporttable" },
                    Child = new ScrollViewer
                    {
                        HorizontalScrollBarVisibility = table.Alignments.Count <= 2 ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = new MarkdownTableView { Block = table, FitColumns = true },
                    },
                },
                MathBlock math => new MathView { Latex = math.Latex, Margin = new Thickness(8) },
                ImageBlock image => new MarkdownImageView { Url = image.Url, Alt = image.Alt, Classes = { "imagecard" } },
                ThematicBreakBlock => new Border { Height = 1, Classes = { "artifactdivider" }, Margin = new Thickness(0, 8) },
                RawTextBlock raw => new SelectableTextBlock { Text = raw.Text, TextWrapping = TextWrapping.Wrap },
                _ => null,
            };
            if (control is not null) Children.Add(control);
        }
    }
}
