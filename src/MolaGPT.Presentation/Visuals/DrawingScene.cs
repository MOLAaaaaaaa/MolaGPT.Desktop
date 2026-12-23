namespace MolaGPT.Presentation.Visuals;

public readonly record struct ScenePoint(double X, double Y);

public readonly record struct SceneBox(double Left, double Top, double Width, double Height);

/// <summary>A line or outline in screen coordinates. <paramref name="Color"/>
/// is a palette index, −1 for the neutral colour.</summary>
public sealed record ScenePath(IReadOnlyList<ScenePoint> Points, bool Closed, bool Filled, bool Dashed, int Color, IReadOnlyList<ScenePoint>? Arrow);

/// <summary>A circle; a dot is one with no outline, filled solid.</summary>
public sealed record SceneCircle(ScenePoint Center, double Radius, bool Filled, bool Dashed, bool IsDot, int Color);

/// <summary>Text to place. Each spot is an anchor, the direction the text sits
/// in from there, and the gap; (0, 0) centres it on the anchor.</summary>
public sealed record SceneLabel(string Text, int Color, IReadOnlyList<(double X, double Y, double Dx, double Dy, double Gap)> Spots, int Area);

/// <summary>
/// The mola-ui 2.0 drawing: shapes in mathematical coordinates (y up, both axes
/// to the same scale) turned into screen geometry, with labels kept off the
/// lines and off each other.
///
/// With no range given the view fits the shapes and only ever grows, so the
/// picture does not rescale under a slider being dragged.
/// </summary>
public sealed class DrawingScene
{
    private const int MaxShapes = 500;
    private const int MaxPoints = 2000;
    private const double Margin = 30;

    private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal)
    {
        ["line"] = "线", ["polyline"] = "折线", ["polygon"] = "多边形", ["rect"] = "矩形",
        ["circle"] = "圆", ["arc"] = "弧", ["point"] = "点", ["text"] = "文字",
    };

    private enum Kind { Path, Circle, Dot, Text }

    private sealed record Shape(Kind Kind, IReadOnlyList<ScenePoint> Points, bool Closed, double Radius, ScenePoint? Middle, Dictionary<string, object?> Written)
    {
        public bool Is(string name) => MolaUiExpression.Truthy(Written.GetValueOrDefault(name));
        public bool Filled => Written.GetValueOrDefault("fill") is not false;
        public int Color => Written.GetValueOrDefault("color") is double c && c >= 1 && c == Math.Floor(c) ? ((int)c - 1) % 6 : -1;
        public string? Label => (Kind == Kind.Text ? Written.GetValueOrDefault("text") : Written.GetValueOrDefault("label")) is { } v
            && MolaUiExpression.Text(v) is { Length: > 0 } text ? text : null;
    }

    private readonly List<Shape> _shapes;
    private readonly (double Min, double Max)? _x;
    private readonly (double Min, double Max)? _y;
    private (double X0, double X1, double Y0, double Y1) _seen;

    private readonly List<object> _marks = new();
    private readonly List<SceneLabel> _labels = new();
    private readonly List<(ScenePoint A, ScenePoint B)> _strokes = new();
    private readonly List<(double X0, double X1, double Y0, double Y1, ScenePoint Center, double Size)> _areas = new();

    /// <param name="previous">The scene this one replaces, whose view it keeps.</param>
    public DrawingScene(IReadOnlyDictionary<string, object?> props, DrawingScene? previous)
    {
        // An element of shapes may itself be an expression giving several.
        var written = (props.GetValueOrDefault("shapes") as List<object?> ?? [])
            .SelectMany(item => item is List<object?> several ? several : [item]).Take(MaxShapes).ToList();
        if (written.Count == 0) throw new MolaUiExpressionException("shapes 里没有图形");

        _shapes = new List<Shape>();
        for (var i = 0; i < written.Count; i++)
        {
            if (written[i] is not Dictionary<string, object?> map) throw new MolaUiExpressionException($"第 {i + 1} 个图形不是对象");
            if (map.TryGetValue("if", out var condition) && !MolaUiExpression.Truthy(condition)) continue;
            if (Read(map, i + 1) is { Points.Count: > 0 } shape && shape.Points.All(p => double.IsFinite(p.X) && double.IsFinite(p.Y)) && double.IsFinite(shape.Radius))
                _shapes.Add(shape);
        }

        _x = Range(props.GetValueOrDefault("x"));
        _y = Range(props.GetValueOrDefault("y"));
        _seen = Bounds();
        if (previous is { IsEmpty: false } before && !IsEmpty)
        {
            _seen = (Math.Min(_seen.X0, before._seen.X0), Math.Max(_seen.X1, before._seen.X1),
                Math.Min(_seen.Y0, before._seen.Y0), Math.Max(_seen.Y1, before._seen.Y1));
        }
        else if (previous is not null && IsEmpty)
        {
            _seen = previous._seen;
        }
    }

    public bool IsEmpty => _shapes.Count == 0;
    public double Width { get; private set; }
    public double Height { get; private set; }
    /// <summary>Each a <see cref="ScenePath"/> or <see cref="SceneCircle"/>, in the order written: later ones sit on top.</summary>
    public IReadOnlyList<object> Marks => _marks;
    public IReadOnlyList<SceneLabel> Labels => _labels;

    // ---- reading ---------------------------------------------------------------

    /// <summary>A field left out is the model's mistake and is reported. One
    /// that has no number right now (an image at infinity) only means the shape
    /// is not drawn at this moment.</summary>
    private static Shape? Read(Dictionary<string, object?> map, int order)
    {
        var type = MolaUiExpression.Text(map.GetValueOrDefault("type"));
        void Need(params string[] fields)
        {
            foreach (var field in fields)
                if (!map.ContainsKey(field)) throw new MolaUiExpressionException($"第 {order} 个图形（{Names[type]}）缺少 {field}");
        }

        ScenePoint At(string field) => Point(map.GetValueOrDefault(field));
        double Value(string field) => map.GetValueOrDefault(field) is double d ? d : double.NaN;
        Shape Path(IReadOnlyList<ScenePoint> points, bool closed = false, ScenePoint? middle = null) => new(Kind.Path, points, closed, 0, middle, map);

        switch (type)
        {
            case "line":
                if (!map.ContainsKey("to") && map.ContainsKey("angle"))
                {
                    Need("from", "length");
                    return Path([At("from"), Along(At("from"), Value("length"), Value("angle"))]);
                }

                Need("from", "to");
                return Path([At("from"), At("to")]);
            case "polyline" or "polygon":
                Need("points");
                return Path((map["points"] as List<object?> ?? []).Take(MaxPoints).Select(Point).ToList(), type == "polygon");
            case "rect":
            {
                Need("center", "size");
                var center = At("center");
                var size = At("size");
                var angle = (map.ContainsKey("angle") ? Value("angle") : 0) * Math.PI / 180;
                ScenePoint Corner(int sx, int sy)
                {
                    var (x, y) = (sx * size.X / 2, sy * size.Y / 2);
                    return new ScenePoint(center.X + x * Math.Cos(angle) - y * Math.Sin(angle), center.Y + x * Math.Sin(angle) + y * Math.Cos(angle));
                }

                return Path([Corner(-1, -1), Corner(1, -1), Corner(1, 1), Corner(-1, 1)], true);
            }
            case "arc":
            {
                Need("center", "r", "start", "end");
                var (center, r, start, end) = (At("center"), Value("r"), Value("start"), Value("end"));
                if (!double.IsFinite(start) || !double.IsFinite(end)) return null;
                var steps = (int)Math.Clamp(Math.Ceiling(Math.Abs(end - start) / 3), 2, 180);
                ScenePoint On(double k) => Along(center, r, start + (end - start) * k / steps);
                return Path(Enumerable.Range(0, steps + 1).Select(k => On(k)).ToList(), false, On(steps / 2d));
            }
            case "circle":
                Need("center", "r");
                return new Shape(Kind.Circle, [At("center")], true, Math.Abs(Value("r")), null, map);
            case "point":
                Need("at");
                return new Shape(Kind.Dot, [At("at")], false, 0, null, map);
            case "text":
                Need("at", "text");
                return new Shape(Kind.Text, [At("at")], false, 0, null, map);
            default:
                throw new MolaUiExpressionException($"第 {order} 个图形的 type 不支持 {type}");
        }
    }

    private static ScenePoint Along(ScenePoint from, double length, double degrees) =>
        new(from.X + length * Math.Cos(degrees * Math.PI / 180), from.Y + length * Math.Sin(degrees * Math.PI / 180));

    private static ScenePoint Point(object? value) =>
        value is List<object?> { Count: >= 2 } l && l[0] is double x && l[1] is double y ? new ScenePoint(x, y) : new ScenePoint(double.NaN, double.NaN);

    private static (double, double)? Range(object? value) =>
        Point(value) is var p && double.IsFinite(p.X) && double.IsFinite(p.Y) && p.X < p.Y ? (p.X, p.Y) : null;

    private (double X0, double X1, double Y0, double Y1) Bounds()
    {
        var box = (X0: double.PositiveInfinity, X1: double.NegativeInfinity, Y0: double.PositiveInfinity, Y1: double.NegativeInfinity);
        foreach (var shape in _shapes)
        foreach (var p in shape.Points)
        {
            box = (Math.Min(box.X0, p.X - shape.Radius), Math.Max(box.X1, p.X + shape.Radius),
                Math.Min(box.Y0, p.Y - shape.Radius), Math.Max(box.Y1, p.Y + shape.Radius));
        }

        return box;
    }

    // ---- layout ----------------------------------------------------------------

    /// <summary>Works out size and geometry for the width on offer.</summary>
    public void Layout(double available)
    {
        _marks.Clear();
        _labels.Clear();
        _strokes.Clear();
        _areas.Clear();
        Width = Math.Clamp(available, 240, 760);
        Height = 0;
        if (IsEmpty && !double.IsFinite(_seen.X0)) return;

        var (x0, x1) = _x ?? (_seen.X0, _seen.X1);
        var (y0, y1) = _y ?? (_seen.Y0, _seen.Y1);
        var span = Math.Max(x1 - x0, y1 - y0);
        if (!(span > 0)) span = 1;
        // Everything on one line still gets some height (or width).
        if (span * 0.2 - (x1 - x0) is > 0 and var dx) (x0, x1) = (x0 - dx / 2, x1 + dx / 2);
        if (span * 0.2 - (y1 - y0) is > 0 and var dy) (y0, y1) = (y0 - dy / 2, y1 + dy / 2);

        var inner = Width - Margin * 2;
        Height = Math.Round(Math.Clamp(inner * (y1 - y0) / (x1 - x0) + Margin * 2, 150, Width < 520 ? Width : 440));
        var scale = Math.Min(inner / (x1 - x0), (Height - Margin * 2) / (y1 - y0));
        ScenePoint Screen(ScenePoint p) => new(Width / 2 + (p.X - (x0 + x1) / 2) * scale, Height / 2 - (p.Y - (y0 + y1) / 2) * scale);
        if (IsEmpty) return;

        var box = Bounds();
        var middle = Screen(new ScenePoint((box.X0 + box.X1) / 2, (box.Y0 + box.Y1) / 2));
        foreach (var shape in _shapes) Add(shape, Screen, scale, middle);
    }

    private static readonly (double Dx, double Dy)[] Around = [(0, -1), (0, 1), (.75, -.75), (-.75, -.75), (.75, .75), (-.75, .75), (1, 0), (-1, 0)];

    private void Label(Shape shape, IReadOnlyList<(double, double, double, double, double)> spots, int area = -1)
    {
        if (shape.Label is { } text) _labels.Add(new SceneLabel(text, shape.Color, spots, area));
    }

    private void LabelBeside(Shape shape, ScenePoint at, double dx, double dy, double gap = 6) =>
        Label(shape, [(at.X, at.Y, dx, dy, gap), .. Around.Select(a => (at.X, at.Y, a.Dx, a.Dy, gap))]);

    /// <summary>A closed shape's label goes in the middle when there is room,
    /// otherwise around the outside.</summary>
    private void LabelInside(Shape shape, ScenePoint center, double x0, double x1, double y0, double y1, bool roomy, double size)
    {
        _areas.Add((x0, x1, y0, y1, center, size));
        var round = shape.Kind == Kind.Circle ? .71 : 1;
        (double, double, double, double, double) Corner(double x, double y, int dx, int dy) =>
            (center.X + (x - center.X) * round, center.Y + (y - center.Y) * round, dx, dy, 2);
        var spots = new List<(double, double, double, double, double)>();
        if (roomy) spots.Add((center.X, center.Y, 0, 0, 0));
        spots.AddRange([(center.X, y0, 0, -1, 5), (center.X, y1, 0, 1, 5), (x1, center.Y, 1, 0, 6), (x0, center.Y, -1, 0, 6),
            Corner(x1, y0, 1, -1), Corner(x0, y0, -1, -1), Corner(x1, y1, 1, 1), Corner(x0, y1, -1, 1)]);
        Label(shape, spots, _areas.Count - 1);
    }

    private void Add(Shape shape, Func<ScenePoint, ScenePoint> screen, double scale, ScenePoint middle)
    {
        var points = shape.Points.Select(screen).ToList();
        var first = points[0];
        switch (shape.Kind)
        {
            case Kind.Text:
                Label(shape, [(first.X, first.Y, 0, 0, 0)]);
                return;
            case Kind.Dot:
            {
                _marks.Add(new SceneCircle(first, 4, true, false, true, shape.Color));
                var (dx, dy) = (first.X - middle.X, first.Y - middle.Y);
                var distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance < 4) LabelBeside(shape, first, .7, -.7, 9);
                else LabelBeside(shape, first, dx / distance, dy / distance, 9);
                return;
            }
            case Kind.Circle:
            {
                var r = shape.Radius * scale;
                _marks.Add(new SceneCircle(first, r, shape.Filled, shape.Is("dashed"), false, shape.Color));
                ScenePoint Ring(int k) => new(first.X + r * Math.Cos(k * Math.PI / 12), first.Y + r * Math.Sin(k * Math.PI / 12));
                for (var k = 0; k < 24; k++) _strokes.Add((Ring(k), Ring(k + 1)));
                LabelInside(shape, first, first.X - r, first.X + r, first.Y - r, first.Y + r, r >= 26 && shape.Filled, Math.PI * r * r);
                return;
            }
        }

        var last = points[^1];
        var before = points.Take(points.Count - 1).Reverse().Cast<ScenePoint?>().FirstOrDefault(p => Distance(p!.Value, last) > .5);
        if (before is not { } from) return;
        var length = Distance(from, last);
        var (ux, uy) = ((last.X - from.X) / length, (last.Y - from.Y) / length);
        for (var i = 1; i < points.Count; i++) _strokes.Add((points[i - 1], points[i]));
        if (shape.Closed) _strokes.Add((last, first));

        var arrow = shape.Is("arrow");
        ScenePoint[]? head = null;
        var line = points;
        if (arrow)
        {
            var h = Math.Clamp(length * .6, 6, 11);
            line = [.. points];
            line[^1] = new ScenePoint(last.X - ux * h * .8, last.Y - uy * h * .8);
            ScenePoint Wing(int side) => new(last.X - ux * h - uy * side * h * .42, last.Y - uy * h + ux * side * h * .42);
            head = [last, Wing(1), Wing(-1)];
        }

        _marks.Add(new ScenePath(line, shape.Closed, shape.Closed && shape.Filled, shape.Is("dashed"), shape.Color, head));

        if (shape.Middle is { } arcMiddle)
        {
            var c = screen(Point(shape.Written["center"]));
            var m = screen(arcMiddle);
            var d = Math.Max(1e-6, Distance(c, m));
            LabelBeside(shape, m, (m.X - c.X) / d, (m.Y - c.Y) / d, 4);
        }
        else if (shape.Closed)
        {
            var (x0, x1) = (points.Min(p => p.X), points.Max(p => p.X));
            var (y0, y1) = (points.Min(p => p.Y), points.Max(p => p.Y));
            var size = Math.Abs(points.Select((p, i) => p.X * points[(i + 1) % points.Count].Y - points[(i + 1) % points.Count].X * p.Y).Sum()) / 2;
            LabelInside(shape, new ScenePoint(points.Average(p => p.X), points.Average(p => p.Y)), x0, x1, y0, y1, Math.Min(x1 - x0, y1 - y0) >= 26, size);
        }
        else if (arrow || points.Count > 2)
        {
            LabelBeside(shape, last, ux, uy);
        }
        else
        {
            // Beside the middle of the line, on the side facing out of the picture.
            var side = ((first.X + last.X) / 2 - middle.X) * -uy + ((first.Y + last.Y) / 2 - middle.Y) * ux >= 0 ? 1 : -1;
            var (nx, ny) = (-uy * side, ux * side);
            (double, double, double, double, double) On(double k, int s) =>
                (first.X + (last.X - first.X) * k, first.Y + (last.Y - first.Y) * k, nx * s, ny * s, 6);
            Label(shape, [On(.5, 1), On(.5, -1), On(.3, 1), On(.7, 1), On(.3, -1), On(.7, -1), (last.X, last.Y, ux, uy, 6), (first.X, first.Y, -ux, -uy, 6)]);
        }
    }

    private static double Distance(ScenePoint a, ScenePoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    // ---- labels ----------------------------------------------------------------

    /// <summary>
    /// Picks a place for every label: clear of the other labels first, then
    /// crossing as few lines as possible.
    /// </summary>
    /// <param name="sizes">Measured size of each label, in order.</param>
    /// <param name="chosen">Spots used last time, updated in place. One that is
    /// still as good as any is kept, so labels do not hop about while a slider
    /// is dragged.</param>
    public SceneBox[] Place(IReadOnlyList<(double Width, double Height)> sizes, List<int> chosen)
    {
        var step = Math.Max(1, (int)Math.Ceiling(_strokes.Count / 600d));
        var lines = _strokes.Where((_, i) => i % step == 0).ToList();
        var result = new SceneBox[_labels.Count];
        var placed = new List<SceneBox>();
        while (chosen.Count < _labels.Count) chosen.Add(-1);

        // Text with a fixed position claims its place before the movable labels.
        foreach (var k in Enumerable.Range(0, _labels.Count).OrderBy(i => _labels[i].Spots.Count > 1))
        {
            var label = _labels[k];
            var (w, h) = sizes[k];
            var nested = label.Area >= 0 && _areas.Any(a => a.Size < _areas[label.Area].Size * .8
                && a.X0 < _areas[label.Area].Center.X && _areas[label.Area].Center.X < a.X1
                && a.Y0 < _areas[label.Area].Center.Y && _areas[label.Area].Center.Y < a.Y1);
            var boxes = label.Spots.Select(s => new SceneBox(
                Math.Clamp(s.X + s.Dx * (s.Gap + w / 2) - w / 2, 2, Math.Max(2, Width - w - 2)),
                Math.Clamp(s.Y + s.Dy * (s.Gap + h / 2) - h / 2, 2, Math.Max(2, Height - h - 2)), w, h)).ToList();
            var costs = boxes.Select((box, i) =>
                placed.Count(p => box.Left < p.Left + p.Width && p.Left < box.Left + w && box.Top < p.Top + p.Height && p.Top < box.Top + h) * 100
                + lines.Count(l => Crosses(l.A, l.B, box.Left + 1, box.Top + 2, w - 2, h - 4))
                // The middle of a shape that contains another belongs to the inner one.
                + (nested && label.Spots[i] is { Dx: 0, Dy: 0 } ? 3 : 0)).ToList();
            var best = costs.Min();
            var pick = chosen[k] >= 0 && chosen[k] < costs.Count && costs[chosen[k]] == best ? chosen[k] : costs.IndexOf(best);
            chosen[k] = pick;
            result[k] = boxes[pick];
            placed.Add(boxes[pick]);
        }

        return result;
    }

    /// <summary>Whether a segment passes through a box (Liang–Barsky).</summary>
    private static bool Crosses(ScenePoint a, ScenePoint b, double left, double top, double width, double height)
    {
        var (dx, dy) = (b.X - a.X, b.Y - a.Y);
        double from = 0, to = 1;
        foreach (var (p, q) in ((double, double)[])[(-dx, a.X - left), (dx, left + width - a.X), (-dy, a.Y - top), (dy, top + height - a.Y)])
        {
            if (p == 0)
            {
                if (q < 0) return false;
                continue;
            }

            if (p < 0) from = Math.Max(from, q / p);
            else to = Math.Min(to, q / p);
            if (from > to) return false;
        }

        return true;
    }
}
