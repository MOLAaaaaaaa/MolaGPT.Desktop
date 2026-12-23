using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MolaGPT.Presentation.Visuals;

// Props of the inline components, validated here so the views only ever see
// well-formed specs. Errors are written for the reader of a folded fallback,
// in the user's language, and name the field at fault.

public sealed record PlotParam(string Name, double Min, double Max, double Default, double Step);

public enum CurveKind
{
    /// <summary>y = f(x)</summary>
    ExplicitY,
    /// <summary>x = g(y)</summary>
    ExplicitX,
    /// <summary>F(x, y) = 0, traced as a zero set.</summary>
    Implicit,
    /// <summary>r = f(θ)</summary>
    Polar,
    /// <summary>(x(t), y(t))</summary>
    Parametric,
}

public sealed class PlotCurve
{
    public required CurveKind Kind { get; init; }
    public required string Source { get; init; }
    public string? Label { get; init; }
    public string? Latex { get; init; }
    public string? Error { get; init; }
    /// <summary>Evaluator over <see cref="FunctionPlotSpec.VariableOrder"/>.</summary>
    public Func<double[], double>? Fn { get; init; }
    /// <summary>Second component of a parametric curve.</summary>
    public Func<double[], double>? FnY { get; init; }
    public double TMin { get; init; }
    public double TMax { get; init; }
}

public sealed record FunctionPlotSpec(
    string? Title,
    IReadOnlyList<PlotCurve> Curves,
    IReadOnlyList<PlotParam> Params,
    (double Min, double Max)? X,
    (double Min, double Max)? Y)
{
    public const int MaxCurves = 6;
    public const int MaxParams = 4;

    /// <summary>Value slots every compiled curve reads: x, y, then the curve
    /// parameter under each name models use for it, then the sliders.</summary>
    public static readonly string[] FixedVariables = ["x", "y", "t", "theta", "θ"];

    /// <summary>Variables supplied from outside, with no slider of their own.
    /// One named like a fixed variable (theta) takes over that slot in curves
    /// that do not run along it.</summary>
    public IReadOnlyList<string> Externals { get; init; } = [];

    public IReadOnlyList<string> VariableOrder => Order(Params, Externals);

    private static string[] Order(IEnumerable<PlotParam> parameters, IEnumerable<string> externals)
    {
        var names = FixedVariables.Concat(parameters.Select(p => p.Name)).ToList();
        names.AddRange(externals.Where(name => !names.Contains(name)));
        return names.ToArray();
    }

    public static bool TryParse(JsonElement props, out FunctionPlotSpec? spec, out string? error) =>
        TryParse(props, null, out spec, out error);

    /// <param name="externals">Names whose values the host will keep supplying;
    /// null for a plot that stands alone.</param>
    public static bool TryParse(JsonElement props, IReadOnlyList<string>? externals, out FunctionPlotSpec? spec, out string? error)
    {
        spec = null;
        error = null;

        var title = VisualJson.String(props, "title");
        var parameters = new List<PlotParam>();
        var defaultSteps = new HashSet<string>(StringComparer.Ordinal);
        if (props.TryGetProperty("params", out var paramsNode) && paramsNode.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in paramsNode.EnumerateArray())
            {
                if (parameters.Count >= MaxParams) break;
                if (!TryParseParam(item, out var param, out error)) return false;
                if (parameters.Any(p => p.Name == param!.Name))
                {
                    error = $"参数 {param!.Name} 重复";
                    return false;
                }

                parameters.Add(param!);
                if (VisualJson.Number(item, "step") is not > 0) defaultSteps.Add(param!.Name);
            }
        }

        var x = VisualJson.Range(props, "x", out var xError);
        // A range worked out from state can be empty for a moment; the plot then
        // chooses its own rather than disappearing.
        if (xError is not null && externals is null) { error = xError; return false; }
        var y = VisualJson.Range(props, "y", out var yError);
        if (yError is not null && externals is null) { error = yError; return false; }

        if (!props.TryGetProperty("functions", out var functions))
            props.TryGetProperty("curves", out functions);
        if (functions.ValueKind == JsonValueKind.String || functions.ValueKind == JsonValueKind.Object)
            functions = JsonDocument.Parse($"[{functions.GetRawText()}]").RootElement.Clone();
        if (functions.ValueKind != JsonValueKind.Array || functions.GetArrayLength() == 0)
        {
            error = "functions 至少需要一条曲线";
            return false;
        }

        var order = Order(parameters, externals ?? []);
        var known = order;
        var counting = new HashSet<string>(StringComparer.Ordinal);
        var curves = new List<PlotCurve>();
        foreach (var item in functions.EnumerateArray())
        {
            if (curves.Count >= MaxCurves) break;
            curves.Add(ParseCurve(item, order, known, counting, externals ?? []));
        }

        // A slider that counts terms, given no step, moves in whole numbers: a
        // 0.1 step only makes the readout disagree with the terms drawn.
        var sliders = parameters
            .Select(p => counting.Contains(p.Name) && defaultSteps.Contains(p.Name)
                && p.Min == Math.Floor(p.Min) && p.Max == Math.Floor(p.Max)
                    ? p with { Step = 1, Default = Math.Floor(p.Default + 0.5) }
                    : p)
            .ToList();
        spec = new FunctionPlotSpec(title, curves, sliders, x, y) { Externals = externals ?? [] };
        return true;
    }

    /// <summary>A range prop by itself, null when absent or not (yet) a range.</summary>
    public static (double Min, double Max)? ReadRange(JsonElement props, string name) => VisualJson.Range(props, name, out _);

    private static bool TryParseParam(JsonElement item, out PlotParam? param, out string? error)
    {
        param = null;
        error = null;
        var name = VisualJson.String(item, "name")?.Trim();
        if (string.IsNullOrEmpty(name) || !Regex.IsMatch(name, @"^[\p{L}_][\p{L}\p{Nd}_]{0,11}$"))
        {
            error = "params[].name 必须是简短的变量名";
            return false;
        }

        if (FixedVariables.Contains(name) || name is "e" or "pi")
        {
            error = $"参数名 {name} 与保留名冲突";
            return false;
        }

        var min = VisualJson.Number(item, "min");
        var max = VisualJson.Number(item, "max");
        if (min is null || max is null || !(min < max))
        {
            error = $"参数 {name} 需要 min < max";
            return false;
        }

        var value = Math.Clamp(VisualJson.Number(item, "default") ?? VisualJson.Number(item, "value") ?? (min.Value + max.Value) / 2, min.Value, max.Value);
        var step = VisualJson.Number(item, "step") is { } s && s > 0 ? s : NiceStep((max.Value - min.Value) / 100);
        param = new PlotParam(name, min.Value, max.Value, value, step);
        return true;
    }

    private static PlotCurve ParseCurve(JsonElement item, string[] order, string[] known, HashSet<string> counting, IReadOnlyList<string> externals)
    {
        string? label = null;
        string? expr = null;
        string? px = null;
        string? py = null;
        (double Min, double Max)? t = null;

        switch (item.ValueKind)
        {
            case JsonValueKind.String:
                expr = item.GetString();
                break;
            case JsonValueKind.Object:
                label = VisualJson.String(item, "label");
                expr = VisualJson.String(item, "expr") ?? VisualJson.String(item, "fn");
                px = VisualJson.String(item, "x");
                py = VisualJson.String(item, "y");
                t = VisualJson.Range(item, "t", out _) ?? VisualJson.Range(item, "theta", out _);
                break;
        }

        try
        {
            if (!string.IsNullOrWhiteSpace(px) && !string.IsNullOrWhiteSpace(py))
            {
                var ex = Parse(px, known, counting);
                var ey = Parse(py, known, counting);
                return new PlotCurve
                {
                    Kind = CurveKind.Parametric,
                    Source = $"({px}, {py})",
                    Label = label,
                    Latex = $@"\left({ex.ToLatex()},\ {ey.ToLatex()}\right)",
                    Fn = ex.Compile(order),
                    FnY = ey.Compile(order),
                    TMin = t?.Min ?? 0,
                    TMax = t?.Max ?? Math.Tau,
                };
            }

            if (string.IsNullOrWhiteSpace(expr))
                return Broken(expr ?? string.Empty, label, "缺少 expr");

            return ParseEquation(expr.Trim(), label, t, order, known, counting, externals);
        }
        catch (MathSyntaxException ex)
        {
            return Broken(expr ?? $"({px}, {py})", label, ex.Message);
        }
    }

    private static PlotCurve ParseEquation(
        string text, string? label, (double Min, double Max)? t, string[] order, string[] known, HashSet<string> counting, IReadOnlyList<string> externals)
    {
        // In a piecewise function "==" is a comparison, not a slip for "=".
        var normalized = text.Contains('?') ? text : text.Replace("==", "=", StringComparison.Ordinal);
        var parts = SplitTopLevel(normalized);
        if (parts.Length > 2) return Broken(text, label, "只能有一个等号");

        if (parts.Length == 1)
        {
            var e = Parse(normalized, known, counting);
            var vars = e.Variables;
            var usesY = vars.Contains("y");
            var usesX = vars.Contains("x");
            if (usesY && usesX)
                return Implicit(text, label, e, Parse("0", known, counting), order);
            if (usesY)
                return Broken(text, label, "只含 y 时请写成 x = …");
            return Explicit(CurveKind.ExplicitY, text, label, "y", e, order, externals);
        }

        var lhs = parts[0].Trim();
        var rhs = parts[1].Trim();
        if (lhs.Length == 0 || rhs.Length == 0) return Broken(text, label, "等式不完整");

        if (lhs == "y" || Regex.IsMatch(lhs, @"^[A-Za-z]\s*\(\s*x\s*\)$"))
            return Explicit(CurveKind.ExplicitY, text, label, lhs == "y" ? "y" : lhs, Parse(rhs, known, counting), order, externals);
        if (lhs == "x")
            return Explicit(CurveKind.ExplicitX, text, label, "x", Parse(rhs, known, counting), order, externals);
        if (lhs is "r" or "ρ")
        {
            var polar = Parse(rhs, known, counting);
            return new PlotCurve
            {
                Kind = CurveKind.Polar,
                Source = text,
                Label = label,
                Latex = "r = " + polar.ToLatex(),
                Fn = polar.Compile(order),
                TMin = t?.Min ?? 0,
                TMax = t?.Max ?? Math.Tau,
            };
        }

        return Implicit(text, label, Parse(lhs, known, counting), Parse(rhs, known, counting), order);
    }

    /// <summary>Parses one of a curve's expressions, noting which sliders serve
    /// as sum / product bounds.</summary>
    private static MathExpression Parse(string text, string[] known, HashSet<string> counting)
    {
        var e = MathExpression.Parse(text, known);
        counting.UnionWith(e.CountingVariables);
        return e;
    }

    /// <summary>Splits on equals signs outside brackets only: the one in
    /// sum(k=1, …) belongs to the sum.</summary>
    private static string[] SplitTopLevel(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '(' or '[' or '（': depth++; break;
                case ')' or ']' or '）': depth--; break;
                // ==, !=, <= and >= compare; only a lone "=" makes an equation.
                case '=' or '!' or '<' or '>' when i + 1 < text.Length && text[i + 1] == '=': i++; break;
                case '=' when depth == 0:
                    parts.Add(text[start..i]);
                    start = i + 1;
                    break;
            }
        }

        parts.Add(text[start..]);
        return parts.ToArray();
    }

    private static PlotCurve Explicit(CurveKind kind, string text, string? label, string lhs, MathExpression e, string[] order, IReadOnlyList<string> externals)
    {
        var allowed = kind == CurveKind.ExplicitY ? "x" : "y";
        var stray = e.Variables.FirstOrDefault(v => FixedVariables.Contains(v) && v != allowed && !externals.Contains(v));
        if (stray is not null)
            return Broken(text, label, kind == CurveKind.ExplicitY ? $"y = … 右边只能用 x（出现了 {stray}）" : $"x = … 右边只能用 y（出现了 {stray}）");

        var head = lhs.Length > 1 ? lhs.Replace(" ", string.Empty, StringComparison.Ordinal) : lhs;
        return new PlotCurve
        {
            Kind = kind,
            Source = text,
            Label = label,
            Latex = head + " = " + e.ToLatex(),
            Fn = e.Compile(order),
        };
    }

    private static PlotCurve Implicit(string text, string? label, MathExpression lhs, MathExpression rhs, string[] order)
    {
        var fl = lhs.Compile(order);
        var fr = rhs.Compile(order);
        return new PlotCurve
        {
            Kind = CurveKind.Implicit,
            Source = text,
            Label = label,
            Latex = lhs.ToLatex() + " = " + rhs.ToLatex(),
            Fn = v => fl(v) - fr(v),
        };
    }

    private static PlotCurve Broken(string text, string? label, string error) => new()
    {
        Kind = CurveKind.ExplicitY,
        Source = text,
        Label = label,
        Error = error,
    };

    public static double NiceStep(double raw)
    {
        if (!(raw > 0) || double.IsInfinity(raw)) return 0.01;
        var exponent = Math.Floor(Math.Log10(raw));
        var fraction = raw / Math.Pow(10, exponent);
        var nice = fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10;
        return nice * Math.Pow(10, exponent);
    }
}

public enum ChartType
{
    Line,
    Bar,
    Area,
    Scatter,
    Pie,
}

public sealed record ChartSeries(string Name, IReadOnlyList<double?> Values, IReadOnlyList<(double X, double Y)> Points);

public sealed record ChartSpec(
    string? Title,
    ChartType Type,
    IReadOnlyList<string> Categories,
    IReadOnlyList<ChartSeries> Series,
    string? Unit,
    bool Stacked)
{
    public const int MaxSeries = 8;
    public const int MaxPoints = 2000;

    /// <summary>Length of the longest series as written, which may be more than was kept.</summary>
    public int TotalPoints { get; init; }

    public static bool TryParse(JsonElement props, out ChartSpec? spec, out string? error)
    {
        spec = null;
        error = null;

        var typeText = (VisualJson.String(props, "type") ?? "line").Trim().ToLowerInvariant();
        ChartType type;
        switch (typeText)
        {
            case "line" or "折线" or "spline": type = ChartType.Line; break;
            case "bar" or "column" or "柱状" or "horizontal-bar": type = ChartType.Bar; break;
            case "area" or "面积": type = ChartType.Area; break;
            case "scatter" or "point" or "散点": type = ChartType.Scatter; break;
            case "pie" or "donut" or "doughnut" or "饼图": type = ChartType.Pie; break;
            default:
                error = $"type 不支持 {typeText}，可用 line / bar / area / scatter / pie";
                return false;
        }

        var categories = new List<string>();
        foreach (var key in (string[])["x", "labels", "categories"])
        {
            if (props.TryGetProperty(key, out var xs) && xs.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in xs.EnumerateArray())
                {
                    if (categories.Count >= MaxPoints) break;
                    categories.Add(item.ValueKind switch
                    {
                        JsonValueKind.String => item.GetString() ?? string.Empty,
                        JsonValueKind.Number => MathExpression.FormatNumber(item.GetDouble()),
                        _ => item.GetRawText(),
                    });
                }

                break;
            }
        }

        var seriesNodes = new List<JsonElement>();
        if (props.TryGetProperty("series", out var seriesNode))
        {
            if (seriesNode.ValueKind == JsonValueKind.Array) seriesNodes.AddRange(seriesNode.EnumerateArray());
            else if (seriesNode.ValueKind == JsonValueKind.Object) seriesNodes.Add(seriesNode);
        }
        else if (props.TryGetProperty("data", out _))
        {
            seriesNodes.Add(props);
        }

        var series = new List<ChartSeries>();
        var total = 0;
        foreach (var node in seriesNodes)
        {
            if (series.Count >= MaxSeries) break;
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                error = "series[].data 必须是数组";
                return false;
            }

            total = Math.Max(total, data.GetArrayLength());
            var name = VisualJson.String(node, "name") ?? $"系列 {series.Count + 1}";
            var values = new List<double?>();
            var points = new List<(double, double)>();
            if (type == ChartType.Scatter)
            {
                ReadPoints(data, points);
            }
            else
            {
                foreach (var item in data.EnumerateArray())
                {
                    if (values.Count >= MaxPoints) break;
                    values.Add(item.ValueKind == JsonValueKind.Number ? item.GetDouble()
                        : item.ValueKind == JsonValueKind.String && double.TryParse(item.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
                        : item.ValueKind == JsonValueKind.Object && VisualJson.Number(item, "value") is { } v ? v
                        : null);
                }
            }

            series.Add(new ChartSeries(name, values, points));
        }

        if (series.Count == 0 || series.All(s => s.Values.All(v => v is null) && s.Points.Count == 0))
        {
            error = "series 里没有可用的数据";
            return false;
        }

        if (type != ChartType.Scatter)
        {
            var length = series.Max(s => s.Values.Count);
            for (var i = categories.Count; i < length; i++)
                categories.Add((i + 1).ToString(CultureInfo.InvariantCulture));
        }

        var stacked = props.TryGetProperty("stacked", out var stackedNode) && stackedNode.ValueKind == JsonValueKind.True;
        spec = new ChartSpec(VisualJson.String(props, "title"), type, categories, series, VisualJson.String(props, "unit"), stacked) { TotalPoints = total };
        return true;
    }

    private static void ReadPoints(JsonElement data, List<(double, double)> points)
    {
        var items = data.EnumerateArray().ToList();
        if (items.Count > 0 && items.All(i => i.ValueKind == JsonValueKind.Number))
        {
            for (var i = 0; i + 1 < items.Count && points.Count < MaxPoints; i += 2)
                points.Add((items[i].GetDouble(), items[i + 1].GetDouble()));
            return;
        }

        foreach (var item in items)
        {
            if (points.Count >= MaxPoints) break;
            if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 2
                && item[0].ValueKind == JsonValueKind.Number && item[1].ValueKind == JsonValueKind.Number)
            {
                points.Add((item[0].GetDouble(), item[1].GetDouble()));
            }
            else if (item.ValueKind == JsonValueKind.Object
                     && VisualJson.Number(item, "x") is { } x && VisualJson.Number(item, "y") is { } y)
            {
                points.Add((x, y));
            }
        }
    }
}

internal static class VisualJson
{
    public static string? String(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;

    public static double? Number(JsonElement owner, string name)
    {
        if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty(name, out var node)) return null;
        if (node.ValueKind == JsonValueKind.Number) return node.GetDouble();
        if (node.ValueKind == JsonValueKind.String)
        {
            var text = node.GetString() ?? string.Empty;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return value;
            // "2*pi", "-pi" — ranges are often written the way the reader thinks of them.
            try
            {
                var e = MathExpression.Parse(text);
                if (e.Variables.Count == 0) return e.Compile(Array.Empty<string>())(Array.Empty<double>());
            }
            catch (MathSyntaxException)
            {
            }
        }

        return null;
    }

    public static (double Min, double Max)? Range(JsonElement owner, string name, out string? error)
    {
        error = null;
        if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty(name, out var node) || node.ValueKind == JsonValueKind.Null)
            return null;
        if (node.ValueKind != JsonValueKind.Array || node.GetArrayLength() != 2)
        {
            error = $"{name} 应写成 [最小值, 最大值]";
            return null;
        }

        var wrapper = JsonDocument.Parse($"{{\"a\":{node[0].GetRawText()},\"b\":{node[1].GetRawText()}}}").RootElement;
        var min = Number(wrapper, "a");
        var max = Number(wrapper, "b");
        if (min is null || max is null || !(min < max) || double.IsInfinity(min.Value) || double.IsInfinity(max.Value))
        {
            error = $"{name} 需要满足 最小值 < 最大值";
            return null;
        }

        return (min.Value, max.Value);
    }
}
