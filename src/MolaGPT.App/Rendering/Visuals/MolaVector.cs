using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Controls.Primitives;

namespace MolaGPT.App.Rendering;

/// <summary>Flat SVG geometry only. Never give model XML to a document or resource loader.</summary>
internal sealed class MolaVector : TemplatedControl
{
    private static readonly Lazy<Dictionary<string, string>> Icons = new(() =>
    {
        using var reader = new StreamReader(typeof(MolaVector).Assembly.GetManifestResourceStream("mola-icons.txt")!);
        return reader.ReadToEnd().Split('\n').Where(l => l.Contains('|')).Select(l => l.Split('|'))
            .ToDictionary(p => p[0], p => p[1].TrimEnd());
    });

    private static readonly Dictionary<string, Geometry> Glyphs = new();
    private readonly List<(Geometry Shape, string Fill, string Stroke, double Width)> _shapes = [];
    private Rect _box = new(0, 0, 24, 24);

    public MolaVector()
    {
        ClipToBounds = true;
        Bind(ForegroundProperty, this.GetResourceObservable("Brush.Text.Primary"));
    }

    static MolaVector() => AffectsRender<MolaVector>(ForegroundProperty);

    public bool Load(object? icon)
    {
        _shapes.Clear();
        InvalidateVisual();
        if (icon is string name && Icons.Value.TryGetValue(name, out var path))
        {
            _box = new Rect(0, 0, 24, 24);
            if (!Glyphs.TryGetValue(name, out var glyph)) Glyphs[name] = glyph = StreamGeometry.Parse(path);
            _shapes.Add((glyph, "none", "currentColor", 2));
            return true;
        }
        var xml = icon is Dictionary<string, object?> map ? map.GetValueOrDefault("svg") as string : icon as string;
        if (xml is null || xml.Length > 16384 || !xml.TrimStart().StartsWith("<svg", StringComparison.Ordinal)
            || xml.Contains("<!") || xml.Contains("<?")) return false;
        try
        {
            var root = XElement.Parse(xml);
            var b = Numbers((string?)root.Attribute("viewBox") ?? "0 0 24 24");
            if (root.Name.LocalName != "svg" || b.Length != 4 || b[2] < 1 || b[3] < 1) return false;
            _box = new Rect(b[0], b[1], b[2], b[3]);
            foreach (var e in root.Elements())
            {
                if (_shapes.Count >= 128 || e.HasElements) return false;
                string Style(string key, string fallback) => (string?)e.Attribute(key) ?? (string?)root.Attribute(key) ?? fallback;
                double N(string key) => Scalar((string?)e.Attribute(key) ?? "0");
                EllipseGeometry Oval(double x, double y) => new(new Rect(N("cx") - x, N("cy") - y, 2 * x, 2 * y));
                var shape = e.Name.LocalName switch
                {
                    "path" => StreamGeometry.Parse((string?)e.Attribute("d") ?? ""),
                    "line" => new LineGeometry(new Point(N("x1"), N("y1")), new Point(N("x2"), N("y2"))),
                    "rect" => new RectangleGeometry(new Rect(N("x"), N("y"), Math.Max(0,N("width")), Math.Max(0,N("height"))), N("rx"), N("rx")),
                    "circle" => Oval(N("r"), N("r")),
                    "ellipse" => Oval(N("rx"), N("ry")),
                    "polygon" or "polyline" => StreamGeometry.Parse("M" + (string?)e.Attribute("points") + (e.Name.LocalName == "polygon" ? " Z" : "")),
                    _ => (Geometry?)null,
                };
                if (shape is null || !double.IsFinite(shape.Bounds.Width + shape.Bounds.Height)) return false;
                _shapes.Add((shape, Style("fill", "currentColor"), Style("stroke", "none"), Math.Clamp(Scalar(Style("stroke-width", "1")), 0, 1000)));
            }
            return _shapes.Count > 0;
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or FormatException or ArgumentException or InvalidOperationException or OverflowException or IndexOutOfRangeException)
        {
            return false;
        }
    }

    private static double Scalar(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && Math.Abs(n) <= 100000 ? n : throw new FormatException();

    private static double[] Numbers(string s) => Regex.Split(s.Trim(), @"[\s,]+").Select(Scalar).ToArray();

    private IBrush? Ink(string color) => color switch
    {
        "none" => null,
        _ when color.StartsWith('#') && color.Length is 4 or 7 && Color.TryParse(color, out var c) => new SolidColorBrush(c),
        _ => Foreground,
    };

    public override void Render(DrawingContext context)
    {
        var scale = Math.Min(Bounds.Width / _box.Width, Bounds.Height / _box.Height);
        if (scale <= 0) return;
        var matrix = Matrix.CreateTranslation(-_box.Center.X, -_box.Center.Y) * Matrix.CreateScale(scale, scale)
            * Matrix.CreateTranslation(Bounds.Width / 2, Bounds.Height / 2);
        using (context.PushTransform(matrix))
            foreach (var (shape, fill, stroke, width) in _shapes)
                context.DrawGeometry(Ink(fill), Ink(stroke) is { } brush && width > 0
                    ? new Pen(brush, width, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round) : null, shape);
    }
}
