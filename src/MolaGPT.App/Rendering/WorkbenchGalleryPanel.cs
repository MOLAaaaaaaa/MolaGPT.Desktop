using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using MolaGPT.App.Views;

namespace MolaGPT.App.Rendering;

/// <summary>
/// The gallery knows every image's aspect ratio. Lay out the whole feed so
/// the scrollbar stays stable, but keep controls only around the viewport.
/// </summary>
public sealed class WorkbenchGalleryPanel : MasonryPanel
{
    private readonly Dictionary<ImageWorkbenchResult, Rect> _visible = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<ImageWorkbenchResult, Control> _cards = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<Control> _spare = new();
    private ObservableCollection<ImageWorkbenchResult>? _items;
    private Rect _viewport;

    public WorkbenchGalleryPanel()
    {
        EffectiveViewportChanged += (_, e) =>
        {
            _viewport = e.EffectiveViewport;
            InvalidateMeasure();
        };
    }

    public required IDataTemplate ItemTemplate { get; init; }

    public ObservableCollection<ImageWorkbenchResult>? ItemsSource
    {
        get => _items;
        set
        {
            if (_items == value) return;
            if (_items is not null) _items.CollectionChanged -= ItemsChanged;
            _items = value;
            if (_items is not null) _items.CollectionChanged += ItemsChanged;
            InvalidateMeasure();
        }
    }

    private void ItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateMeasure();

    protected override Size MeasureOverride(Size availableSize)
    {
        var (columns, width) = Resolve(availableSize.Width);
        var bottoms = NewColumns(columns);
        _visible.Clear();
        var area = _viewport.Inflate(240);
        if (_items is not null)
        {
            foreach (var image in _items)
            {
                var column = Shortest(bottoms);
                // WorkbenchGalleryTemplate: 1px border and a fixed two-line caption.
                var pixels = image.ImageSize;
                var height = 88 + (pixels.Width > 0 ? Math.Ceiling(Math.Max(0, width - 2) * pixels.Height / pixels.Width) : 0);
                var rect = new Rect(column * (width + ColumnSpacing), bottoms[column] + RowSpacing, width, height);
                bottoms[column] = rect.Bottom;
                if (area.Intersects(rect)) _visible.Add(image, rect);
            }
        }

        foreach (var (image, card) in _cards)
        {
            if (_visible.ContainsKey(image)) continue;
            card.IsVisible = false;
            card.DataContext = null;
            _cards.Remove(image);
            _spare.Push(card);
        }
        foreach (var (image, rect) in _visible)
        {
            if (!_cards.TryGetValue(image, out var card))
            {
                if (!_spare.TryPop(out card))
                {
                    card = ItemTemplate.Build(image)!;
                    Children.Add(card);
                }
                card.DataContext = image;
                card.IsVisible = true;
                _cards.Add(image, card);
            }
            card.Measure(rect.Size);
        }
        return new Size(columns * width + (columns - 1) * ColumnSpacing, TallestColumn(bottoms));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (image, rect) in _visible) _cards[image].Arrange(rect);
        return finalSize;
    }
}
