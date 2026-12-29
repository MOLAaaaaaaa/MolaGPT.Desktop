using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MolaGPT.App.Rendering;
using MolaGPT.Storage.Repositories;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Views;

public sealed class DispatchOverview : Border
{
    private SubagentRow? _row;

    public DispatchOverview()
    {
        CornerRadius = new CornerRadius(12);
        BorderThickness = new Thickness(1);
        Margin = new Thickness(0, 6);
        Padding = new Thickness(10);
        MaxWidth = 560;
        HorizontalAlignment = HorizontalAlignment.Left;
        ActualThemeVariantChanged += (_, _) => Refresh();
        DataContextChanged += (_, _) => BindRow();
        AttachedToVisualTree += (_, _) => BindRow();
        DetachedFromVisualTree += (_, _) => BindRow(clear: true);
    }

    // Fill up to MaxWidth, so folding or switching views does not change the width.
    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        return double.IsInfinity(availableSize.Width) ? size : size.WithWidth(availableSize.Width);
    }

    private void BindRow(bool clear = false)
    {
        if (_row != null)
            foreach (var agent in _row.Agents) agent.PropertyChanged -= Changed;
        _row = !clear && VisualRoot != null && DataContext is SubagentRow { IsDispatch: true } row ? row : null;
        if (_row != null)
            foreach (var agent in _row.Agents) agent.PropertyChanged += Changed;
        Refresh();
    }

    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SubagentViewModel.Dispatch)) Refresh();
    }

    private static Button ActionButton(string text, Action action)
    {
        var button = new Button { Content = text, FontSize = 12, Padding = new Thickness(9, 6), Classes = { "ghost" } };
        button.Click += (_, _) => action();
        return button;
    }

    private IBrush ColorOf(DispatchCard t)
    {
        var key = t.IsWarning ? "Brush.Warning.Foreground" : t.IsFailure ? "Brush.Danger.Foreground"
            : t.IsCompleted ? "Brush.Success.Foreground" : t.Status == "running" ? "Brush.Info" : "Brush.Text.Secondary";
        return (IBrush)this.FindResource(ActualThemeVariant, key)!;
    }

    private void Refresh()
    {
        if (_row is not { } row) { Child = null; return; }
        var tasks = row.Agents.Select(x => x.Dispatch).OfType<DispatchCard>().ToArray();
        var stack = new StackPanel { Spacing = 6 };
        var head = new DockPanel { LastChildFill = false };
        var toggle = ActionButton(row.Graph ? "列表" : "关系图", () => { row.Graph = !row.Graph; Refresh(); });
        DockPanel.SetDock(toggle, Dock.Right);
        head.Children.Add(toggle);
        var title = ActionButton("", () => { row.Expanded = !row.Expanded; Refresh(); });
        title.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7,
            Children =
            {
                new ToolChevron { ClosedAngle = -90, OpenAngle = 0, IsExpanded = row.Expanded, VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = $"已委派 {tasks.Length} 个任务  ·  {tasks.Count(t => !t.IsActive)} 已结束", VerticalAlignment = VerticalAlignment.Center }
            }
        };
        title.HorizontalContentAlignment = HorizontalAlignment.Left;
        title.Padding = new Thickness(4, 6);
        title.FontSize = 13;
        head.Children.Add(title);
        stack.Children.Add(head);
        Child = stack;
        if (!row.Expanded || tasks.Length == 0) return;
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(row.Graph ? "Auto,60,*" : "*") };
        stack.Children.Add(grid);
        if (row.Graph)
        {
            grid.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 6,
                Children = { new Image { Source = WorkEnginePicker.Icon(null), Width = 23, Height = 23 },
                    new TextBlock { Text = "主对话", FontSize = 12, VerticalAlignment = VerticalAlignment.Center } }
            });
            var lines = new Links(tasks.Select(ColorOf).ToArray());
            Grid.SetColumn(lines, 1);
            grid.Children.Add(lines);
        }
        var nodes = new StackPanel { Spacing = 6 };
        Grid.SetColumn(nodes, row.Graph ? 2 : 0);
        grid.Children.Add(nodes);
        foreach (var task in tasks)
        {
            var color = ColorOf(task);
            var node = ActionButton("", () =>
            {
                if (TopLevel.GetTopLevel(this)?.DataContext is not MainViewModel main) return;
                if (task.Status == "waiting" && task.WaitReason == "question")
                {
                    _ = main.OpenConversationAsync(task.ChildId);
                    return;
                }
                if (task.AwaitsApproval)
                {
                    main.Composer.Approvals.SelectSource(task.ChildId);
                    return;
                }
                main.Chat.InspectDispatch(task.Id);
                main.ShowSubagentListCommand.Execute(null);
            });
            node.HorizontalAlignment = node.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            node.Height = 56;
            node.Background = (IBrush)this.FindResource(ActualThemeVariant, "Brush.Bg.Tertiary")!;
            node.BorderThickness = new Thickness(1);
            node.BorderBrush = (IBrush)this.FindResource(ActualThemeVariant, "Brush.Border")!;
            node.CornerRadius = new CornerRadius(9);
            var body = new DockPanel();
            body.Children.Add(new Image { Source = WorkEnginePicker.Icon(task.ProviderId), Width = 22, Height = 22, Margin = new Thickness(0, 0, 8, 0) });
            var status = new TextBlock { TextWrapping = TextWrapping.NoWrap, Text = task.CanRetry ? "需关注" : task.StateText, Foreground = color, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(status, Dock.Right);
            body.Children.Add(status);
            body.Children.Add(new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Margin = new Thickness(0, 0, 6, 0),
                Children =
                {
                    new TextBlock { Text = task.Title, Foreground = (IBrush)this.FindResource(ActualThemeVariant, "Brush.Text.Primary")!, FontSize = 13, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = task.CanRetry ? task.ReportText : row.Graph ? task.ProviderName : task.ProviderName + " · " + task.Detail,
                        FontSize = 11, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = task.CanRetry ? color : (IBrush)this.FindResource(ActualThemeVariant, "Brush.Text.Secondary")! }
                }
            });
            node.Tag = task.Id;
            node.Classes.Add("dispatchnode");
            if (TopLevel.GetTopLevel(this) is MainWindow owner)
            {
                node.PointerEntered += owner.OnDispatchHover;
                node.PointerExited += owner.OnDispatchHover;
            }
            node.Content = body;
            ToolTip.SetTip(node, task.Label);
            nodes.Children.Add(node);
        }
    }

    private sealed class Links(IBrush[] colors) : Control
    {
        public override void Render(DrawingContext context)
        {
            var w = Bounds.Width;
            var mid = Bounds.Height / 2;
            for (var i = 0; i < colors.Length; i++)
            {
                var y = 28 + i * 62;
                var path = new StreamGeometry();
                using (var g = path.Open())
                {
                    g.BeginFigure(new Point(5, mid), false);
                    g.CubicBezierTo(new Point(w * .6, mid), new Point(w * .4, y), new Point(w, y));
                    g.EndFigure(false);
                }
                context.DrawGeometry(null, new Pen(colors[i], 1.4), path);
            }
        }
    }
}
