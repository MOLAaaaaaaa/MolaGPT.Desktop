using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MolaGPT.Presentation.Visuals;

namespace MolaGPT.App.Rendering;

/// <summary>
/// The looks of a <see cref="MolaUi2Widget"/>. Every node keeps its control for
/// as long as the widget keeps the node, so a slider being dragged is never
/// rebuilt under the pointer — not by its own effects, nor by the rest of the
/// answer arriving.
///
/// The model decides what is there; how it looks is decided here and in
/// TranscriptView's styles. There are no style props to honour.
/// </summary>
internal sealed partial class MolaUi2View : UserControl
{
    private const double Gap = 14;
    private static readonly HashSet<string> Wide = new(StringComparer.Ordinal) { "chart", "function-plot", "data-table", "drawing", "svg", "card", "stat-grid", "card-grid" };

    private readonly TextBlock _title = new() { FontSize = 14, FontWeight = FontWeight.SemiBold };
    private readonly StackPanel _box = new() { Spacing = Gap };
    private Dictionary<MolaUi2Node, Slot> _slots = new(ReferenceEqualityComparer.Instance);
    private Dictionary<MolaUi2Node, Slot> _kept = new(ReferenceEqualityComparer.Instance);
    private bool _due;

    public MolaUi2Widget Widget { get; }

    public MolaUi2View(MolaUi2Widget widget)
    {
        Widget = widget;
        var root = new StackPanel { Spacing = Gap, Margin = new Thickness(14, 12, 14, 14) };
        root.Children.Add(_title);
        root.Children.Add(_box);
        Content = new Border { Classes = { "uiblockframe" }, Child = root };
        HorizontalAlignment = HorizontalAlignment.Stretch;
        Sync();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Widget.Changed += OnWidgetChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Widget.Changed -= OnWidgetChanged;
    }

    // The frame spans the answer column like the other components.
    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        return double.IsInfinity(availableSize.Width) ? size : size.WithWidth(availableSize.Width);
    }

    /// <summary>One repaint per frame however fast the slider reports.</summary>
    private void OnWidgetChanged()
    {
        if (_due) return;
        _due = true;
        Dispatcher.UIThread.Post(() =>
        {
            _due = false;
            Widget.Refresh();
            Sync();
        }, DispatcherPriority.Render);
    }

    // ---- tree -----------------------------------------------------------------

    /// <summary>What stands on screen for one node.</summary>
    private sealed class Slot(Control? body)
    {
        public Border Root { get; } = new();
        public Control? Body { get; } = body;
        /// <summary>Shows the node's current props; returns what is wrong with them, if anything.</summary>
        public Func<MolaUi2Node, string?>? Paint { get; init; }
        /// <summary>Where the children go, for a container.</summary>
        public Panel? Box { get; init; }
        /// <summary>Runs on every sync, after the children are in place.</summary>
        public Action<MolaUi2Node>? Arranged { get; init; }
        public int Version { get; set; } = -1;
        public string? Problem { get; set; }
        public TextBlock? Message { get; set; }
    }

    public void Sync()
    {
        _title.IsVisible = !string.IsNullOrWhiteSpace(Widget.Title);
        RichText.Set(_title, Widget.Title);
        _kept = new Dictionary<MolaUi2Node, Slot>(ReferenceEqualityComparer.Instance);
        Sync(_box, Widget.Children, -1);
        _slots = _kept;
    }

    private void Sync(Panel box, IReadOnlyList<MolaUi2Node> nodes, int active)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (!_slots.TryGetValue(node, out var slot)) slot = Create(node, box is AutoFitGrid);
            _kept[node] = slot;
            if (i >= box.Children.Count) box.Children.Add(slot.Root);
            else if (box.Children[i] != slot.Root) box.Children[i] = slot.Root;

            slot.Root.IsVisible = node.IsVisible && (active < 0 || i == active);
            if (!slot.Root.IsVisible) continue;
            if (slot.Version != node.Version && node.Failure is null) slot.Problem = slot.Paint?.Invoke(node);
            slot.Version = node.Version;
            Show(slot, node);
            if (slot.Box is not { } inner) continue;
            Sync(inner, node.Children, node.Component == "tabs" ? Widget.ActiveTab(node) : -1);
            slot.Arranged?.Invoke(node);
        }

        while (box.Children.Count > nodes.Count) box.Children.RemoveAt(box.Children.Count - 1);
    }

    /// <summary>A component that cannot be shown says why and leaves the rest
    /// alone. While the answer is still arriving it may only be early.</summary>
    private void Show(Slot slot, MolaUi2Node node)
    {
        if ((node.Failure ?? slot.Problem) is not { } reason)
        {
            if (slot.Root.Child != slot.Body) slot.Root.Child = slot.Body;
            return;
        }

        slot.Message ??= new TextBlock { Classes = { "muted" }, FontSize = 12 };
        slot.Message.Text = Widget.IsFinal ? $"{(Wide.Contains(node.Component) ? "组件" : "这一项")}无法显示：{reason}" : "…";
        slot.Root.Child = slot.Message;
    }

    private Slot Create(MolaUi2Node node, bool inRow)
    {
        if (node.IsPending) return new Slot(Placeholder(node.Component));
        return node.Component switch
        {
            "row" or "grid" => Row(),
            "column" or "box" => Stack(),
            "icon" or "svg" => Vector(node.Component == "icon"),
            "divider" => Divider(),
            "badge" => Badge(),
            "progress" => Progress(),
            "card" => Card(),
            "tabs" => Tabs(),
            "tab" => Stack(),
            "text" => TextOf(),
            "metric" => Metric(),
            "slider" => SliderOf(node),
            "number" => Number(node, inRow),
            "select" => Select(node),
            "toggle" => Toggle(node),
            "button" => ButtonOf(node),
            "chart" => Chart(node),
            "function-plot" => Plot(),
            "drawing" => Drawing(),
            "data-table" => Data<DataTableSpec, DataTableView>(DataTableSpec.TryParse, (spec, before) => new DataTableView(spec, true, before)),
            "stat-grid" => Data<StatGridSpec, StatGridView>(StatGridSpec.TryParse, (spec, _) => new StatGridView(spec, true)),
            "card-grid" => Data<CardGridSpec, CardGridView>(CardGridSpec.TryParse, (spec, before) => new CardGridView(spec, true, before)),
            _ => new Slot(null),
        };
    }

    private static Control Placeholder(string component) => new Border
    {
        Classes = { "uiblockplaceholder" },
        Margin = default,
        Height = 96,
        Child = new TextBlock
        {
            Text = component switch
            {
                "function-plot" => "正在绘制函数图像…",
                "chart" => "正在生成图表…",
                "data-table" => "正在生成表格…",
                "stat-grid" => "正在生成指标…",
                "drawing" => "正在绘制示意图…",
                _ => "正在生成卡片…",
            },
            Classes = { "muted" },
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

    // ---- layout ---------------------------------------------------------------

    private static Slot Row()
    {
        var grid = new AutoFitGrid { MinColumnWidth = 150, MaxColumns = 6, Spacing = 16 };
        return new Slot(grid)
        {
            Box = grid,
            Arranged = node =>
            {
                grid.MaxColumns = (int)Math.Clamp(node.Number("columns", node.Component == "grid" ? 2 : 6), 1, 6);
                grid.MinColumnWidth = node.Children.Any(c => Wide.Contains(c.Component)) ? 260 : 150;
            },
        };
    }

    private static Slot Stack()
    {
        var box = new StackPanel { Spacing = Gap };
        return new Slot(box) { Box = box };
    }

    private static Slot Card()
    {
        var title = new TextBlock { FontSize = 13, FontWeight = FontWeight.SemiBold };
        var box = new StackPanel { Spacing = Gap };
        var stack = new StackPanel { Spacing = 10, Children = { title, box } };
        return new Slot(new Border { Classes = { "uigroup" }, Child = stack })
        {
            Box = box,
            Paint = node =>
            {
                title.IsVisible = !string.IsNullOrWhiteSpace(node.Text("title"));
                RichText.Set(title, node.Text("title"), node.Props.GetValueOrDefault("icon"));
                return null;
            },
        };
    }

    private Slot Tabs()
    {
        var bar = new WrapPanel();
        var pages = new StackPanel();
        var root = new StackPanel { Spacing = Gap, Children = { Segments(bar), pages } };
        return new Slot(root)
        {
            Box = pages,
            Arranged = node =>
            {
                while (bar.Children.Count > node.Children.Count) bar.Children.RemoveAt(bar.Children.Count - 1);
                for (var i = 0; i < node.Children.Count; i++)
                {
                    if (i == bar.Children.Count)
                    {
                        var index = i;
                        var button = new Button { Classes = { "uisegment" }, Content = new TextBlock { FontSize = 12.5 } };
                        button.Click += (_, _) => Widget.SelectTab(node, index);
                        bar.Children.Add(button);
                    }

                    var item = (Button)bar.Children[i];
                    RichText.Set((TextBlock)item.Content!, node.Children[i].Text("label") ?? $"第 {i + 1} 页", node.Children[i].Props.GetValueOrDefault("icon"));
                    item.Classes.Set("active", i == Widget.ActiveTab(node));
                }
            },
        };
    }

    private static Border Segments(WrapPanel bar) =>
        new() { Classes = { "uisegments" }, HorizontalAlignment = HorizontalAlignment.Left, Child = bar };

    // ---- text and figures -----------------------------------------------------

    private static TextBlock Label() => Coloured(new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center }, "Brush.Text.Secondary");

    private static TextBlock Coloured(TextBlock text, string brush)
    {
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(brush));
        return text;
    }

    [GeneratedRegex(@"^#{1,6}\s+")]
    private static partial Regex Heading();

    private static Slot TextOf()
    {
        var block = new TextBlock { LineSpacing = 4 };
        return new Slot(block)
        {
            Paint = node =>
            {
                // Models sometimes write a Markdown heading here.
                var text = node.Text("text") ?? string.Empty;
                var heading = Heading().Match(text);
                var size = heading.Success ? "title" : node.Text("size");
                block.FontSize = size switch { "title" => 14, "note" => 12, _ => 13.5 };
                block.FontWeight = size == "title" ? FontWeight.SemiBold : FontWeight.Normal;
                Coloured(block, size == "note" ? "Brush.Text.Secondary" : "Brush.Text.Primary");
                RichText.Set(block, text[heading.Length..], node.Props.GetValueOrDefault("icon"));
                return null;
            },
        };
    }

    private static Slot Vector(bool icon)
    {
        var view = new MolaVector();
        if (icon) view.HorizontalAlignment = HorizontalAlignment.Left;
        return new Slot(view)
        {
            Paint = node =>
            {
                view.Height = icon ? 24 : 180;
                if (icon) view.Width = 24;
                AutomationProperties.SetName(view, node.Text("label") ?? "");
                return view.Load(node.Text(icon ? "name" : "content")) ? null : icon ? "未找到图标" : "SVG 格式不支持";
            },
        };
    }

    private static Slot Divider()
    {
        var line = new Border { Height = 1 };
        line.Bind(Border.BackgroundProperty, line.GetResourceObservable("Brush.Border"));
        return new Slot(line);
    }

    private static Slot Badge()
    {
        var text = Label();
        var pill = new Border { Child = text, Padding = new Thickness(8, 3), CornerRadius = new CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Left };
        pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("Brush.Bg.Tertiary"));
        return new Slot(pill)
        {
            Paint = node =>
            {
                Coloured(text, node.Text("tone") switch { "good" => "Brush.Success", "bad" => "Brush.Danger.Foreground", _ => "Brush.Text.Secondary" });
                RichText.Set(text, node.Text("text"), node.Props.GetValueOrDefault("icon"));
                return null;
            },
        };
    }

    private static Slot Progress()
    {
        var label = Label();
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6, MinHeight = 0 };
        return new Slot(new StackPanel { Spacing = 6, Children = { label, bar } })
        {
            Paint = node =>
            {
                label.IsVisible = !string.IsNullOrEmpty(node.Text("label"));
                RichText.Set(label, node.Text("label"));
                bar.Value = Math.Clamp(node.Number("value", 0), 0, 1);
                return null;
            },
        };
    }

    private static Slot Metric()
    {
        var label = Label();
        var value = new TextBlock { FontSize = 22, FontWeight = FontWeight.SemiBold };
        var unit = Coloured(new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(5, 0, 0, 4) }, "Brush.Text.Muted");
        var note = Coloured(new TextBlock { FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0) }, "Brush.Text.Secondary");
        // Wraps the unit under a figure too long for the column rather than clipping it.
        var line = new WrapPanel { Children = { value, unit } };
        return new Slot(new StackPanel { Spacing = 1, Children = { label, line, note } })
        {
            Paint = node =>
            {
                RichText.Set(label, node.Text("label"), node.Props.GetValueOrDefault("icon"));
                value.Text = MolaUiFormat.Format(node.Props.GetValueOrDefault("value"), node.Text("format"));
                Coloured(value, node.Text("tone") switch { "good" => "Brush.Success", "bad" => "Brush.Danger.Foreground", _ => "Brush.Text.Primary" });
                unit.Text = node.Text("unit");
                unit.IsVisible = !string.IsNullOrEmpty(unit.Text);
                note.IsVisible = !string.IsNullOrEmpty(node.Text("note"));
                RichText.Set(note, node.Text("note"));
                return null;
            },
        };
    }

    // ---- controls -------------------------------------------------------------

    private Slot SliderOf(MolaUi2Node owner)
    {
        var label = Label();
        var value = Coloured(new TextBlock { FontSize = 13, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }, "Brush.Text.Primary");
        var slider = new Slider { IsSnapToTickEnabled = true };
        // See FunctionPlotView: Fluent reserves room for tick marks that clips the thumb.
        slider.Resources["SliderPreContentMargin"] = new GridLength(4);
        slider.Resources["SliderPostContentMargin"] = new GridLength(4);
        slider.Bind(BackgroundProperty, slider.GetResourceObservable("Brush.Border"));
        var painting = false;
        slider.PropertyChanged += (_, e) =>
        {
            // The snapped value carries floating-point dust; 0.1 steps should read 0.3.
            if (!painting && e.Property == RangeBase.ValueProperty)
                Widget.Set(owner.Bind!, double.Parse(slider.Value.ToString("G12", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { label, value } };
        Grid.SetColumn(value, 1);
        return new Slot(new StackPanel { Children = { header, slider } })
        {
            Paint = node =>
            {
                RichText.Set(label, node.Text("label") ?? owner.Bind);
                value.Text = node.Readout(node.Bound);
                AutomationProperties.SetName(slider, node.Text("label") ?? owner.Bind!);
                var min = node.Number("min", 0);
                var max = Math.Max(min, node.Number("max", 100));
                painting = true;
                slider.Minimum = min;
                slider.Maximum = max;
                slider.TickFrequency = node.Number("step", 0) is > 0 and var step ? step : (max - min) / 100;
                slider.SmallChange = slider.TickFrequency;
                slider.LargeChange = slider.TickFrequency * 10;
                slider.Value = node.Bound is double bound ? bound : min;
                painting = false;
                return null;
            },
        };
    }

    private Slot Number(MolaUi2Node owner, bool inRow)
    {
        var label = Label();
        var input = new TextBox { Classes = { "field" }, MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center };
        var unit = Coloured(new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0) }, "Brush.Text.Muted");
        double min = double.NegativeInfinity, max = double.PositiveInfinity;
        object? shown = null;
        bool Read(out double value) => double.TryParse(input.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

        // Half-typed text (empty, a lone minus, out of range) leaves the state
        // alone; leaving the box puts a valid number back.
        input.TextChanged += (_, _) => { if (input.IsFocused && Read(out var value) && value >= min && value <= max) Widget.Set(owner.Bind!, value); };
        void Commit()
        {
            if (Read(out var value)) shown = Math.Clamp(value, min, max);
            input.Text = MolaUiExpression.Text(shown);
            Widget.Set(owner.Bind!, shown);
        }

        input.LostFocus += (_, _) => Commit();
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); e.Handled = true; } };

        var box = new DockPanel { Children = { unit, input } };
        DockPanel.SetDock(unit, Dock.Right);
        Control root;
        if (inRow)
        {
            root = new StackPanel { Spacing = 5, Children = { label, box } };
        }
        else
        {
            input.Width = 110;
            Grid.SetColumn(box, 1);
            root = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { label, box } };
        }

        return new Slot(root)
        {
            Paint = node =>
            {
                RichText.Set(label, node.Text("label") ?? owner.Bind);
                AutomationProperties.SetName(input, node.Text("label") ?? owner.Bind!);
                unit.Text = node.Text("unit");
                unit.IsVisible = !string.IsNullOrEmpty(unit.Text);
                min = node.Number("min", double.NegativeInfinity);
                max = Math.Max(min, node.Number("max", double.PositiveInfinity));
                shown = node.Bound;
                if (!input.IsFocused) input.Text = MolaUiExpression.Text(node.Bound);
                return null;
            },
        };
    }

    private Slot Select(MolaUi2Node owner)
    {
        var label = Label();
        var host = new Border();
        IReadOnlyList<MolaUi2Option> options = [];
        var painting = false;
        return new Slot(new StackPanel { Spacing = 6, Children = { label, host } })
        {
            Paint = node =>
            {
                label.IsVisible = !string.IsNullOrEmpty(node.Text("label"));
                RichText.Set(label, node.Text("label"), node.Props.GetValueOrDefault("icon"));
                var next = MolaUi2Widget.Options(node.Props.GetValueOrDefault("options"));
                if (host.Child is null || !next.SequenceEqual(options))
                {
                    options = next;
                    host.Child = Choices(options, value => { if (!painting) Widget.Set(owner.Bind!, value); });
                }

                var chosen = options.Select((option, i) => (option, i)).Where(p => Equals(p.option.Value, node.Bound)).Select(p => p.i).DefaultIfEmpty(-1).First();
                painting = true;
                if (host.Child is ComboBox combo) combo.SelectedIndex = chosen;
                else
                {
                    var buttons = ((host.Child as Border)?.Child as Panel ?? (Panel)host.Child!).Children;
                    for (var i = 0; i < buttons.Count; i++) buttons[i].Classes.Set("active", i == chosen);
                }

                painting = false;
                return null;
            },
        };
    }

    /// <summary>A few options are laid out in full — side by side when short,
    /// one per line when long. Only a long list hides behind a drop-down.</summary>
    private static Control Choices(IReadOnlyList<MolaUi2Option> options, Action<object?> choose)
    {
        var brief = options.Count <= 12 && options.Sum(o => o.Label.Length) <= 30;
        if (!brief && options.Count > 6)
        {
            var combo = new ComboBox { Classes = { "field" }, HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = options.Select(o => o.Label).ToList() };
            combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) choose(options[combo.SelectedIndex].Value); };
            return combo;
        }

        Panel panel = brief ? new WrapPanel() : new StackPanel { Spacing = 6 };
        foreach (var option in options)
        {
            var text = new TextBlock { FontSize = brief ? 12.5 : 13 };
            RichText.Set(text, option.Label);
            var button = new Button { Classes = { brief ? "uisegment" : "uichoice" }, Content = text };
            AutomationProperties.SetName(button, option.Label);
            button.Click += (_, _) => choose(option.Value);
            panel.Children.Add(button);
        }

        return brief ? Segments((WrapPanel)panel) : panel;
    }

    private Slot Toggle(MolaUi2Node owner)
    {
        var label = Coloured(new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center }, "Brush.Text.Primary");
        var toggle = new ToggleButton { Classes = { "settingtoggle" }, VerticalAlignment = VerticalAlignment.Center };
        toggle.Click += (_, _) => Widget.Set(owner.Bind!, toggle.IsChecked == true);
        Grid.SetColumn(toggle, 1);
        return new Slot(new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), MinHeight = 28, Children = { label, toggle } })
        {
            Paint = node =>
            {
                RichText.Set(label, node.Text("label") ?? owner.Bind);
                AutomationProperties.SetName(toggle, node.Text("label") ?? owner.Bind!);
                toggle.IsChecked = MolaUiExpression.Truthy(node.Bound);
                return null;
            },
        };
    }

    private Slot ButtonOf(MolaUi2Node owner)
    {
        var text = new TextBlock { FontSize = 13, FontWeight = FontWeight.SemiBold };
        var button = new Button { Classes = { "uiaction" }, Content = text, HorizontalAlignment = HorizontalAlignment.Left };
        var problem = new TextBlock { Classes = { "muted" }, FontSize = 12, IsVisible = false };
        button.Click += (_, _) =>
        {
            var reason = Widget.Apply(owner);
            problem.IsVisible = reason is not null;
            problem.Text = "没有执行：" + reason;
        };
        return new Slot(new StackPanel { Spacing = 5, Children = { button, problem } })
        {
            Paint = node =>
            {
                RichText.Set(text, node.Text("label") ?? "确定", node.Props.GetValueOrDefault("icon"));
                button.IsEnabled = !MolaUiExpression.Truthy(node.Props.GetValueOrDefault("disabled"));
                return null;
            },
        };
    }

    // ---- data and drawings ----------------------------------------------------

    private delegate bool SpecParser<TSpec>(System.Text.Json.JsonElement props, out TSpec? spec, out string? error);

    /// <summary>The 1.0 components take a finished spec, so new data means a new
    /// view; it takes over from the old one whatever the reader had set.</summary>
    private static Slot Data<TSpec, TView>(SpecParser<TSpec> parse, Func<TSpec, TView?, TView> create, Action<MolaUi2Node, TView>? ready = null)
        where TSpec : class where TView : Control
    {
        var host = new Border();
        return new Slot(host)
        {
            Paint = node =>
            {
                if (!parse(MolaUiReader.ToJson(node.Props), out var spec, out var error)) return error ?? "内容无效";
                var view = create(spec!, host.Child as TView);
                host.Child = view;
                ready?.Invoke(node, view);
                return null;
            },
        };
    }

    private Slot Chart(MolaUi2Node owner) => Data<ChartSpec, ChartView>(
        ChartSpec.TryParse,
        (spec, before) => new ChartView(spec, true, before),
        (node, view) =>
        {
            if (owner.Bind is not { } bind) return;
            view.EnablePicking(node.Bound is double at ? (int)at : null, index => Widget.Set(bind, (double)index));
        });

    private static Slot Plot()
    {
        var host = new Border();
        var drawn = string.Empty;
        return new Slot(host)
        {
            Paint = node =>
            {
                // Curves are compiled once; from then on only values and ranges change.
                var props = MolaUiReader.ToJson(node.Props);
                var curves = MolaUiReader.ToJson(node.Props.Where(p => p.Key is not ("x" or "y")).ToDictionary(p => p.Key, p => p.Value)).GetRawText()
                    + string.Join(',', node.Externals.Keys);
                if (host.Child is not FunctionPlotView || curves != drawn)
                {
                    if (!FunctionPlotSpec.TryParse(props, node.Externals.Keys.ToList(), out var spec, out var error)) return error ?? "内容无效";
                    host.Child = new FunctionPlotView(spec!, true);
                    drawn = curves;
                }

                ((FunctionPlotView)host.Child).Update(node.Externals, FunctionPlotSpec.ReadRange(props, "x"), FunctionPlotSpec.ReadRange(props, "y"));
                return null;
            },
        };
    }

    private static Slot Drawing()
    {
        var title = new TextBlock { FontSize = 13, FontWeight = FontWeight.SemiBold };
        var view = new DrawingView();
        return new Slot(new StackPanel { Spacing = 6, Children = { title, view } })
        {
            Paint = node =>
            {
                title.IsVisible = !string.IsNullOrWhiteSpace(node.Text("title"));
                RichText.Set(title, node.Text("title"), node.Props.GetValueOrDefault("icon"));
                try
                {
                    view.Update(node.Props);
                    return null;
                }
                catch (MolaUiExpressionException ex)
                {
                    return ex.Message;
                }
            },
        };
    }
}
