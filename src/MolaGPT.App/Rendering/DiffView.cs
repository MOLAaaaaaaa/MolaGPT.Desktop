using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace MolaGPT.App.Rendering;

/// <summary>The changes to one file, added and removed lines tinted.</summary>
public sealed class DiffView : Decorator
{
    public static readonly StyledProperty<string?> DiffProperty = AvaloniaProperty.Register<DiffView, string?>(nameof(Diff));

    private readonly CodeView _view = new() { Padding = new Thickness(10, 6), IsDiff = true };

    public DiffView() => Child = new ScrollViewer
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Content = _view
    };

    public string? Diff
    {
        get => GetValue(DiffProperty);
        set => SetValue(DiffProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DiffProperty) _view.SetCode(Diff ?? string.Empty, null);
    }
}
