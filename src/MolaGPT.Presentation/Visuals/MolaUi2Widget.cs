using System.Text;
using System.Text.RegularExpressions;

namespace MolaGPT.Presentation.Visuals;

/// <summary>One component of a mola-ui 2.0 tree, with its props evaluated
/// against the current state. A view paints it again when
/// <see cref="Version"/> has moved.</summary>
public sealed class MolaUi2Node
{
    internal MolaUi2Node(string component, string key, string path, IReadOnlyDictionary<string, object?> written, bool pending)
    {
        Component = component;
        Key = key;
        Path = path;
        Written = written;
        IsPending = pending;
    }

    public string Component { get; }
    public string Path { get; }

    /// <summary>Still being written, and of a kind worth holding a place for.</summary>
    public bool IsPending { get; }

    /// <summary>The state name this component reads and writes.</summary>
    public string? Bind { get; internal init; }

    public IReadOnlyList<MolaUi2Node> Children { get; internal set; } = [];

    public bool IsVisible { get; internal set; } = true;
    public string? Failure { get; internal set; }
    public Dictionary<string, object?> Props { get; internal set; } = new();
    public object? Bound { get; internal set; }

    /// <summary>For function-plot: the state values its curves use, by name.</summary>
    public IReadOnlyDictionary<string, double> Externals { get; internal set; } = new Dictionary<string, double>();
    public int Version { get; internal set; }

    public string? Text(string name) => Props.GetValueOrDefault(name) is { } value ? MolaUiExpression.Text(value) : null;
    public double Number(string name, double fallback) => Props.GetValueOrDefault(name) is double value && double.IsFinite(value) ? value : fallback;

    /// <summary>The value with its format and unit, as controls show it.</summary>
    public string Readout(object? value) =>
        MolaUiFormat.Format(value, Text("format")) + (Text("unit") is { Length: > 0 } unit ? " " + unit : string.Empty);

    internal string Key { get; }
    internal IReadOnlyDictionary<string, object?> Written { get; }
    internal Dictionary<string, object?> RawProps { get; init; } = new();
    internal bool IsDynamic { get; init; }
    internal string? Defect { get; init; }
    internal IReadOnlySet<string> PlotNames { get; init; } = new HashSet<string>();
    internal string? Signature { get; set; }
}

public sealed record MolaUi2Option(object? Value, string Label);

/// <summary>
/// A mola-ui 2.0 interface without its looks: the component tree, the state the
/// reader changes, and the expressions between them.
///
/// Loading a longer version of the same source keeps every finished node, so
/// controls work while the rest of the answer is still being written. State the
/// reader has touched outlives the widget (see <see cref="Store"/>): leaving
/// the conversation and coming back finds the sliders where they were.
/// </summary>
public sealed partial class MolaUi2Widget
{
    private static readonly HashSet<string> Containers = new(StringComparer.Ordinal) { "row", "grid", "column", "box", "card", "tabs", "tab" };
    private static readonly HashSet<string> Controls = new(StringComparer.Ordinal) { "slider", "number", "select", "toggle" };
    /// <summary>Components that take long enough to write to need a placeholder.</summary>
    private static readonly HashSet<string> Slow = new(StringComparer.Ordinal) { "function-plot", "chart", "data-table", "stat-grid", "card-grid", "drawing" };
    private static readonly HashSet<string> Simple = new(StringComparer.Ordinal) { "text", "metric", "button", "icon", "svg", "divider", "badge", "progress" };
    private static readonly HashSet<string> Structural = new(StringComparer.Ordinal) { "component", "children", "bind", "set", "if" };

    private Store _store = new();
    private Dictionary<string, object?> _computed = new();
    private Scope _scope = new(new Dictionary<string, object?>(), new Dictionary<string, object?>());

    public static bool Accepts(object? document) =>
        document is Dictionary<string, object?> map && MolaUiExpression.Num(map.GetValueOrDefault("v")) == 2;

    public string? Title { get; private set; }
    public IReadOnlyList<MolaUi2Node> Children { get; private set; } = [];

    /// <summary>No more text is coming; until then a node that cannot be
    /// evaluated is probably waiting for a definition further on.</summary>
    public bool IsFinal { get; private set; }

    /// <summary>State changed and <see cref="Refresh"/> is due.</summary>
    public event Action? Changed;

    public void Load(MolaUiDocument document, string source, bool final)
    {
        var spec = (Dictionary<string, object?>)document.Value!;
        if (!source.StartsWith(_store.Source, StringComparison.Ordinal)) _store = new Store();
        _store.Source = source;
        IsFinal = final;
        Dictionary<string, object?>? Whole(string name) =>
            spec.GetValueOrDefault(name) is Dictionary<string, object?> map && !document.Partial.Contains(map) ? map : null;

        _computed = Whole("computed") ?? new Dictionary<string, object?>();
        // Initial values are written once; after that the reader's own stand.
        foreach (var (name, value) in Whole("state") ?? new Dictionary<string, object?>())
            if (_store.Seeded.Add(name)) _store.Values[name] = value;

        Title = spec.GetValueOrDefault("title") is { } title ? MolaUiExpression.Text(title) : null;
        Children = Arrange(Children, spec.GetValueOrDefault("children") as List<object?>, document.Partial, string.Empty);
        Refresh();
    }

    // ---- tree -----------------------------------------------------------------

    private List<MolaUi2Node> Arrange(IReadOnlyList<MolaUi2Node> previous, List<object?>? written, IReadOnlySet<object> partial, string path)
    {
        var next = new List<MolaUi2Node>();
        foreach (var item in written ?? [])
        {
            if (item is not Dictionary<string, object?> map) continue;
            var children = map.GetValueOrDefault("children") as List<object?>;
            // Tab pages are often written without their component name.
            var component = map.GetValueOrDefault("component") is { } name ? MolaUiExpression.Text(name).Trim()
                : children is null ? string.Empty
                : map.ContainsKey("label") ? "tab" : "card";
            if (component.Length == 0) continue;

            var unfinished = partial.Contains(map) && !(Containers.Contains(component) && children is not null);
            if (unfinished && !Slow.Contains(component)) continue;

            var index = next.Count;
            var key = unfinished ? "…" + component : component + Signature(map.Where(p => p.Key != "children"));
            var node = index < previous.Count && previous[index].Key == key
                ? previous[index]
                : Create(component, key, $"{path}/{index}", map, unfinished);
            if (Containers.Contains(component)) node.Children = Arrange(node.Children, children, partial, node.Path);
            next.Add(node);
        }

        return next;
    }

    private MolaUi2Node Create(string component, string key, string path, Dictionary<string, object?> written, bool unfinished)
    {
        var bind = written.GetValueOrDefault("bind") as string;
        if (string.IsNullOrWhiteSpace(bind)) bind = null;
        // Declaring "picked" in state is all it takes to make charts clickable.
        if (component == "chart" && bind is null && _store.Values.ContainsKey("picked")) bind = "picked";

        var props = MarkExpressions(written.Where(p => !Structural.Contains(p.Key)), component);
        var defect = Controls.Contains(component) && bind is null ? $"{component} 缺少 bind"
            : Containers.Contains(component) || Controls.Contains(component) || Slow.Contains(component) || Simple.Contains(component) ? null
            : $"不认识的组件 {component}";
        return new MolaUi2Node(component, key, path, written, unfinished)
        {
            Bind = bind,
            RawProps = props,
            IsDynamic = bind is not null || component == "function-plot" || IsDynamic(props),
            Defect = defect,
            PlotNames = component == "function-plot"
                ? Identifier().Matches(MolaUiReader.ToJson(props.GetValueOrDefault("functions")).ToString()).Select(m => m.Value).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(),
        };
    }

    [GeneratedRegex(@"[\p{L}_][\p{L}\p{Nd}_]*")]
    private static partial Regex Identifier();

    // ---- expressions the model forgot to mark ---------------------------------

    private static readonly HashSet<string> Lists = new(StringComparer.Ordinal)
        { "series", "data", "rows", "items", "columns", "options", "functions", "shapes", "points" };

    private static readonly HashSet<string> Coordinates = new(StringComparer.Ordinal)
        { "from", "to", "center", "size", "at", "points", "r", "angle", "length", "start", "end" };

    /// <summary>A string where only a list or a coordinate fits is an
    /// expression whose leading "=" was left out.</summary>
    private static Dictionary<string, object?> MarkExpressions(IEnumerable<KeyValuePair<string, object?>> props, string owner)
    {
        var output = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in props)
        {
            if ((owner == "shape" && Coordinates.Contains(key)) || (owner == "drawing" && (key is "x" or "y")))
                output[key] = AsExpression(value);
            else if ((Lists.Contains(key) || (key == "x" && owner == "chart")) && value is string)
                output[key] = AsExpression(value);
            else if ((key is "series" or "shapes") && value is List<object?> items)
                output[key] = items.Select(item => item is Dictionary<string, object?> map ? MarkExpressions(map, key == "shapes" ? "shape" : "series") : item).ToList();
            else
                output[key] = value;
        }

        return output;
    }

    private static object? AsExpression(object? value) => value switch
    {
        List<object?> list => list.Select(AsExpression).ToList(),
        string { Length: > 0 } s when s[0] != '=' => "=" + s,
        _ => value,
    };

    private static bool IsDynamic(object? value) => value switch
    {
        string s => s.StartsWith('=') || s.Contains("{{", StringComparison.Ordinal),
        List<object?> list => list.Any(IsDynamic),
        Dictionary<string, object?> map => map.Values.Any(IsDynamic),
        _ => false,
    };

    // ---- state ----------------------------------------------------------------

    public void Set(string name, object? value)
    {
        _store.Values[name] = value;
        Changed?.Invoke();
    }

    /// <summary>A button's action. Every new value is worked out from the state
    /// before the click, then all are written; on failure nothing is, and the
    /// reason comes back.</summary>
    public string? Apply(MolaUi2Node button)
    {
        if (button.Written.GetValueOrDefault("set") is not Dictionary<string, object?> changes) return null;
        var next = new List<(string, object?)>();
        try
        {
            foreach (var (name, value) in changes) next.Add((name, _scope.Resolve(value)));
        }
        catch (MolaUiExpressionException ex)
        {
            return ex.Message;
        }

        foreach (var (name, value) in next) _store.Values[name] = value;
        Changed?.Invoke();
        return null;
    }

    public int ActiveTab(MolaUi2Node tabs) =>
        Math.Clamp(_store.Tabs.GetValueOrDefault(tabs.Path), 0, Math.Max(0, tabs.Children.Count - 1));

    public void SelectTab(MolaUi2Node tabs, int index)
    {
        _store.Tabs[tabs.Path] = index;
        Changed?.Invoke();
    }

    public static IReadOnlyList<MolaUi2Option> Options(object? options) =>
        (options as List<object?> ?? []).Select(item => item is Dictionary<string, object?> map
            ? new MolaUi2Option(map.GetValueOrDefault("value"), MolaUiExpression.Text(map.GetValueOrDefault("label") ?? map.GetValueOrDefault("value")))
            : new MolaUi2Option(item, MolaUiExpression.Text(item))).ToList();

    // ---- evaluation -----------------------------------------------------------

    /// <summary>Evaluates every visible node against the current state.</summary>
    public void Refresh()
    {
        _scope = new Scope(_store.Values, _computed);
        // Controls supply their starting values first, so a figure written
        // before its slider can already use them.
        Seed(Children);
        foreach (var node in Children) Evaluate(node);
    }

    private void Seed(IEnumerable<MolaUi2Node> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is { IsPending: false, Defect: null, Bind: { } bind } && (Controls.Contains(node.Component) || node.Component == "chart"))
            {
                try
                {
                    if (!_scope.TryGet(bind, out _)) _store.Values[bind] = Initial(node, (Dictionary<string, object?>)_scope.Resolve(node.RawProps)!);
                }
                catch (MolaUiExpressionException)
                {
                    // Reported by the node itself when it is evaluated.
                }
            }

            Seed(node.Children);
        }
    }

    private static object? Initial(MolaUi2Node node, Dictionary<string, object?> props) => node.Component switch
    {
        "slider" or "number" => props.GetValueOrDefault("default") is double given ? given : props.GetValueOrDefault("min") is double min ? min : 0d,
        "select" => props.GetValueOrDefault("default") ?? Options(props.GetValueOrDefault("options")).FirstOrDefault()?.Value,
        "toggle" => props.GetValueOrDefault("default") is true,
        _ => null,
    };

    /// <param name="deep">False for a tab page that is not showing: only its label is needed.</param>
    private void Evaluate(MolaUi2Node node, bool deep = true)
    {
        if (node.IsPending) return;
        var failure = node.Defect;
        if (failure is null)
        {
            try
            {
                node.IsVisible = !node.Written.TryGetValue("if", out var condition) || MolaUiExpression.Truthy(_scope.Resolve(condition));
                if (node.IsVisible && (node.IsDynamic || node.Signature is null || node.Failure is not null))
                {
                    var props = node.IsDynamic ? (Dictionary<string, object?>)_scope.Resolve(node.RawProps)! : node.RawProps;
                    object? bound = null;
                    if (node.Bind is { } bind) _scope.TryGet(bind, out bound);
                    var externals = Externals(node);
                    var signature = Signature(props) + "|" + Signature(bound) + "|" + Signature(externals.ToDictionary(p => p.Key, p => (object?)p.Value));
                    if (signature != node.Signature || node.Failure is not null)
                    {
                        node.Props = props;
                        node.Bound = bound;
                        node.Externals = externals;
                        node.Version++;
                    }

                    node.Signature = signature;
                }
            }
            catch (MolaUiExpressionException ex)
            {
                failure = ex.Message;
            }
        }

        if (failure != node.Failure) node.Version++;
        node.Failure = failure;
        if (!node.IsVisible || !deep) return;
        var active = node.Component == "tabs" ? ActiveTab(node) : -1;
        for (var i = 0; i < node.Children.Count; i++)
            Evaluate(node.Children[i], active < 0 || i == active);
    }

    private Dictionary<string, double> Externals(MolaUi2Node node)
    {
        var values = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var name in node.PlotNames)
            if (name is not ("x" or "y") && _scope.TryGet(name, out var value) && value is double number) values[name] = number;
        return values;
    }

    private static string Signature(object? value)
    {
        var output = new StringBuilder();
        Append(output, value);
        return output.ToString();
    }

    private static string Signature(IEnumerable<KeyValuePair<string, object?>> map) =>
        Signature((object?)new Dictionary<string, object?>(map));

    private static void Append(StringBuilder output, object? value)
    {
        switch (value)
        {
            case Dictionary<string, object?> map:
                output.Append('{');
                foreach (var (key, item) in map) { output.Append(key).Append(':'); Append(output, item); output.Append(','); }
                output.Append('}');
                break;
            case List<object?> list:
                output.Append('[');
                foreach (var item in list) { Append(output, item); output.Append(','); }
                output.Append(']');
                break;
            case string s: output.Append('"').Append(s).Append('"'); break;
            default: output.Append(MolaUiExpression.Text(value)); break;
        }
    }

    /// <summary>Names to values. Computed ones are worked out on demand, once per refresh.</summary>
    private sealed class Scope(Dictionary<string, object?> values, Dictionary<string, object?> computed)
    {
        private readonly Dictionary<string, object?> _done = new(StringComparer.Ordinal);
        private readonly HashSet<string> _running = new(StringComparer.Ordinal);

        public bool TryGet(string name, out object? value)
        {
            if (!computed.TryGetValue(name, out var formula)) return values.TryGetValue(name, out value);
            if (_done.TryGetValue(name, out value)) return true;
            if (!_running.Add(name)) throw new MolaUiExpressionException($"「{name}」循环引用了自己");
            try
            {
                _done[name] = value = Resolve(formula);
            }
            finally
            {
                _running.Remove(name);
            }

            return true;
        }

        /// <summary>Evaluates "=expression" strings and {{expression}} inserts,
        /// throughout nested lists and objects.</summary>
        public object? Resolve(object? value) => value switch
        {
            string s when s.StartsWith("={{", StringComparison.Ordinal) => Fill(s[1..], 0),
            string s when s.StartsWith('=') => MolaUiExpression.Parse(s[1..]).Evaluate(TryGet),
            string s when s.Contains("{{", StringComparison.Ordinal) => Fill(s, 0),
            List<object?> list => list.Select(Resolve).ToList(),
            Dictionary<string, object?> map => map.ToDictionary(p => p.Key, p => Resolve(p.Value), StringComparer.Ordinal),
            _ => value,
        };

        /// <summary>A }} inside quotes does not end the insert, and text chosen
        /// by one may contain inserts of its own.</summary>
        private string Fill(string text, int depth)
        {
            var output = new StringBuilder();
            var at = 0;
            while (true)
            {
                var open = text.IndexOf("{{", at, StringComparison.Ordinal);
                if (open < 0) return output.Append(text, at, text.Length - at).ToString();
                var quote = '\0';
                var end = open + 2;
                for (; end < text.Length; end++)
                {
                    var c = text[end];
                    if (quote != '\0')
                    {
                        if (c == '\\') end++;
                        else if (c == quote) quote = '\0';
                    }
                    else if (c is '"' or '\'') quote = c;
                    else if (c == '}' && end + 1 < text.Length && text[end + 1] == '}') break;
                }

                if (end >= text.Length) return output.Append(text, at, text.Length - at).ToString();
                var value = MolaUiExpression.Parse(text[(open + 2)..end].Trim()).Evaluate(TryGet);
                output.Append(text, at, open - at);
                output.Append(value is double && text.TrimStart().StartsWith("<svg", StringComparison.Ordinal) ? MolaUiExpression.Text(value)
                    : value is string s && s.Contains("{{", StringComparison.Ordinal) && depth < 3 ? Fill(s, depth + 1) : MolaUiFormat.Format(value));
                at = end + 2;
            }
        }
    }

    // The transcript row owns this widget across view recycling.
    private sealed class Store
    {
        public string Source { get; set; } = string.Empty;
        public Dictionary<string, object?> Values { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Seeded { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Tabs { get; } = new(StringComparer.Ordinal);
    }
}
