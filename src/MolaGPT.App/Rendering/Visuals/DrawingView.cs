using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MolaGPT.Presentation.Visuals;

namespace MolaGPT.App.Rendering;

/// <summary>
/// A mola-ui 2.0 drawing. <see cref="DrawingScene"/> works out the geometry;
/// this lays the labels, which can be formulas and so are controls, over a
/// surface that paints the shapes.
/// </summary>
internal sealed class DrawingView : Panel
{
    private readonly Surface _surface;
    private readonly List<TextBlock> _labels = new();
    private DrawingScene? _scene;
    private readonly List<int> _spots = new();
    private readonly List<(string Text, int Color)> _shown = new();

    public DrawingView()
    {
        ClipToBounds = true;
        Children.Add(_surface = new Surface(this));
        ActualThemeVariantChanged += (_, _) => { PaintLabels(); _surface.InvalidateVisual(); };
        AttachedToVisualTree += (_, _) => PaintLabels();
    }

    public void Update(IReadOnlyDictionary<string, object?> props)
    {
        _scene = new DrawingScene(props, _scene);
        // Which labels there are does not depend on the width, only where they go.
        _scene.Layout(Bounds.Width > 0 ? Bounds.Width : 600);
        for (var i = 0; i < _scene.Labels.Count; i++)
        {
            var label = (_scene.Labels[i].Text, _scene.Labels[i].Color);
            if (i < _shown.Count && _shown[i] == label) continue;
            var control = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.NoWrap, IsHitTestVisible = false };
            RichText.Set(control, label.Text);
            if (i < _shown.Count) { Children[i + 1] = _labels[i] = control; _shown[i] = label; }
            else { Children.Add(control); _labels.Add(control); _shown.Add(label); }
        }

        while (_shown.Count > _scene.Labels.Count)
        {
            Children.RemoveAt(_labels.Count);
            _labels.RemoveAt(_labels.Count - 1);
            _shown.RemoveAt(_shown.Count - 1);
        }

        PaintLabels();
        InvalidateMeasure();
        _surface.InvalidateVisual();
    }

    private IBrush Colour(int index, string neutral) => index >= 0
        ? new SolidColorBrush(VisualTheme.Series(this, index))
        : VisualTheme.Brush(this, neutral, Brushes.Gray);

    private void PaintLabels()
    {
        for (var i = 0; i < _shown.Count; i++)
            _labels[i].Foreground = Colour(_shown[i].Color, "Brush.Text.Primary");
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 640 : availableSize.Width;
        foreach (var label in _labels) label.Measure(Size.Infinity);
        _scene?.Layout(width);
        var size = new Size(width, _scene?.Height ?? 0);
        _surface.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _surface.Arrange(new Rect(finalSize));
        // A shape can shrink to nothing at one width and not another; its label
        // then has nowhere to be.
        if (_scene is null || _scene.Labels.Count > _labels.Count) return finalSize;
        var boxes = _scene.Place(_labels.Take(_scene.Labels.Count).Select(l => (l.DesiredSize.Width, l.DesiredSize.Height)).ToList(), _spots);
        var left = Left(finalSize);
        for (var i = 0; i < _labels.Count; i++)
            _labels[i].Arrange(i < boxes.Length ? new Rect(left + boxes[i].Left, boxes[i].Top, boxes[i].Width, boxes[i].Height) : default);
        return finalSize;
    }

    private double Left(Size size) => Math.Max(0, (size.Width - (_scene?.Width ?? 0)) / 2);

    private sealed class Surface(DrawingView owner) : Control
    {
        public override void Render(DrawingContext context) => owner.Paint(context);
    }

    private void Paint(DrawingContext context)
    {
        if (_scene is null) return;
        using var moved = context.PushTransform(Matrix.CreateTranslation(Left(Bounds.Size), 0));

        foreach (var mark in _scene.Marks)
        {
            if (mark is SceneCircle circle) Draw(context, circle);
            else Draw(context, (ScenePath)mark);
        }
    }

    private void Draw(DrawingContext context, SceneCircle circle)
    {
        var brush = Colour(circle.Color, "Brush.Text.Secondary");
        var center = new Point(circle.Center.X, circle.Center.Y);
        if (circle.IsDot) context.DrawEllipse(brush, null, center, circle.Radius, circle.Radius);
        else context.DrawEllipse(circle.Filled ? Tint(brush) : null, Line(brush, circle.Dashed), center, circle.Radius, circle.Radius);
    }

    private void Draw(DrawingContext context, ScenePath path)
    {
        var brush = Colour(path.Color, "Brush.Text.Secondary");
        context.DrawGeometry(path.Filled ? Tint(brush) : null, Line(brush, path.Dashed), Outline(path.Points, path.Closed));
        if (path.Arrow is { } head) context.DrawGeometry(brush, null, Outline(head, true));
    }

    private static IBrush Tint(IBrush brush) => new SolidColorBrush(((ISolidColorBrush)brush).Color, 0.12);

    private static Pen Line(IBrush brush, bool dashed) =>
        new(brush, 2, dashed ? new DashStyle([2.5, 3], 0) : null, PenLineCap.Round, PenLineJoin.Round);

    private static StreamGeometry Outline(IReadOnlyList<ScenePoint> points, bool closed)
    {
        var geometry = new StreamGeometry();
        using var g = geometry.Open();
        g.BeginFigure(new Point(points[0].X, points[0].Y), closed);
        foreach (var p in points.Skip(1)) g.LineTo(new Point(p.X, p.Y));
        g.EndFigure(closed);
        return geometry;
    }
}
