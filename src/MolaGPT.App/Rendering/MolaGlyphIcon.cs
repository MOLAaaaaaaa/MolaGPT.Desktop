using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace MolaGPT.App.Rendering;

/// <summary>
/// MolaGPT 翻车鱼线框图标，用于侧边栏标识 MolaGPT Chat（网页版）对话。
/// </summary>
public sealed class MolaGlyphIcon : Control
{
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<MolaGlyphIcon>();

    private static readonly StreamGeometry OutlineGeometry = BuildOutline();
    private static readonly StreamGeometry SmileGeometry = BuildSmile();
    private static readonly Point EyeCenter = new(8.2, 10.4);

    // 与 Mobile MolaGlyph 一致：绕 (11.5, 12) 缩放 1.06、逆时针转 12°，再平移 (0.5, 0.5)。
    private static readonly Matrix GroupTransform =
        Matrix.CreateTranslation(-11.5, -12.0)
        * Matrix.CreateScale(1.06, 1.06)
        * Matrix.CreateRotation(-12.0 * Math.PI / 180.0)
        * Matrix.CreateTranslation(12.0, 12.5);

    static MolaGlyphIcon()
    {
        AffectsRender<MolaGlyphIcon>(ForegroundProperty);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var brush = Foreground;
        if (brush is null || Bounds.Width <= 0 || Bounds.Height <= 0) return;

        var scale = Math.Min(Bounds.Width, Bounds.Height) / 24.0;
        var offsetX = (Bounds.Width - 24.0 * scale) / 2.0;
        var offsetY = (Bounds.Height - 24.0 * scale) / 2.0;
        var fit = Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offsetX, offsetY);

        var pen = new Pen(brush, 1.9, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        using (context.PushTransform(GroupTransform * fit))
        {
            context.DrawGeometry(null, pen, OutlineGeometry);
            context.DrawEllipse(brush, null, EyeCenter, 1.25, 1.25);
            context.DrawGeometry(null, pen, SmileGeometry);
        }
    }

    private static StreamGeometry BuildOutline()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(11.5, 6.1), isFilled: false);
        ctx.QuadraticBezierTo(new Point(12.8, 3.6), new Point(14.6, 1.6));
        ctx.LineTo(new Point(15.6, 8.0));
        ctx.CubicBezierTo(new Point(16.6, 8.4), new Point(17.4, 9.0), new Point(17.6, 9.8));
        ctx.QuadraticBezierTo(new Point(18.6, 10.9), new Point(17.6, 12.0));
        ctx.QuadraticBezierTo(new Point(18.6, 13.1), new Point(17.6, 14.2));
        ctx.CubicBezierTo(new Point(17.4, 15.0), new Point(16.6, 15.6), new Point(15.6, 16.0));
        ctx.LineTo(new Point(14.6, 22.4));
        ctx.QuadraticBezierTo(new Point(12.8, 20.4), new Point(11.5, 17.9));
        ctx.CubicBezierTo(new Point(7.6, 18.0), new Point(4.5, 15.4), new Point(4.5, 12.0));
        ctx.CubicBezierTo(new Point(4.5, 8.6), new Point(7.6, 6.0), new Point(11.5, 6.1));
        ctx.EndFigure(isClosed: true);
        return g;
    }

    private static StreamGeometry BuildSmile()
    {
        var g = new StreamGeometry();
        using var ctx = g.Open();
        ctx.BeginFigure(new Point(5.6, 13.6), isFilled: false);
        ctx.QuadraticBezierTo(new Point(6.6, 14.3), new Point(7.6, 13.8));
        ctx.EndFigure(isClosed: false);
        return g;
    }
}
