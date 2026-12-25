using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;

namespace MolaGPT.App.Rendering;

/// <summary>Size the capsule once per selection. Animate only its transform,
/// so the enclosing toolbar does not run layout on every frame.</summary>
internal sealed class SlidingSegmentThumb
{
    private readonly Border _thumb;
    private readonly Func<Control?> _selectActive;
    private readonly MatrixTransform _transform = new();
    private readonly ToolMotion _motion;
    private (double X, double Width) _start;
    private (double X, double Width) _end;
    private (double X, double Width) _current;
    private bool _queued;

    public SlidingSegmentThumb(Border thumb, Func<Control?> selectActive, params Control[] segments)
    {
        _thumb = thumb;
        _selectActive = selectActive;
        _motion = new ToolMotion(thumb, Apply);
        thumb.RenderTransformOrigin = RelativePoint.TopLeft;
        thumb.RenderTransform = _transform;
        thumb.AttachedToVisualTree += (_, _) => Sync();
        thumb.DetachedFromVisualTree += (_, _) =>
        {
            _motion.Stop();
            _current = _end = default;
        };
        foreach (var segment in segments) segment.PropertyChanged += OnSegmentChanged;
    }

    private void OnSegmentChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_queued || e.Property != Visual.BoundsProperty && e.Property != Visual.IsVisibleProperty
            && e.Property != ToggleButton.IsCheckedProperty) return;
        // The outgoing and incoming toggle can change in either order.
        _queued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _queued = false;
            Sync();
        }, DispatcherPriority.Loaded);
    }

    public void Sync()
    {
        if (_selectActive() is not { IsVisible: true } target)
        {
            _motion.Stop();
            _thumb.IsVisible = false;
            _current = _end = default;
            return;
        }
        if (target.Bounds.Width <= 0 || target.Bounds.Height <= 0 || _thumb.Parent is not Visual host
            || target.TranslatePoint(default, host) is not { } origin) return;

        var end = (origin.X, target.Bounds.Width);
        if (_end == end) return;
        _start = _current;
        _end = end;
        _thumb.Width = end.Width;
        _thumb.IsVisible = true;
        if (_start.Width > 0 && _thumb.IsEffectivelyVisible)
            _motion.Start(0, 1, TimeSpan.FromMilliseconds(200));
        else
        {
            _motion.Stop();
            Apply(1);
        }
    }

    private void Apply(double progress)
    {
        var x = _start.X + (_end.X - _start.X) * progress;
        var width = _start.Width + (_end.Width - _start.Width) * progress;
        _current = (x, width);
        _transform.Matrix = new Matrix(width / _end.Width, 0, 0, 1, x, 0);
    }
}
