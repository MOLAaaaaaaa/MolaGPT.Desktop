using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using System.ComponentModel;
using System.Text.Json.Nodes;
using MolaGPT.Core.Chat;
using MolaGPT.ViewModels;
using MolaGPT.App.Views;
using MolaGPT.Presentation;
using Avalonia.Platform.Storage;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Rendering;

/// <summary>Native Avalonia view for the tool markup embedded in MolaGPT deltas.</summary>
public sealed class MolaGptMarkupBlockView : ContentControl
{
    public static readonly StyledProperty<MessageViewModel?> MessageProperty =
        AvaloniaProperty.Register<MolaGptMarkupBlockView, MessageViewModel?>(nameof(Message));

    public MessageViewModel? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    private string? _subagentBatch;
    private TextBlock? _subagentLabel;
    private const int PythonPreviewLines = 10;
    private const double PythonPreviewHeight = 180;

    public static readonly StyledProperty<MarkupUnitBlock?> BlockProperty =
        AvaloniaProperty.Register<MolaGptMarkupBlockView, MarkupUnitBlock?>(nameof(Block));

    public MarkupUnitBlock? Block
    {
        get => GetValue(BlockProperty);
        set => SetValue(BlockProperty, value);
    }

    public static readonly StyledProperty<bool> DetailsOnlyProperty =
        AvaloniaProperty.Register<MolaGptMarkupBlockView, bool>(nameof(DetailsOnly));

    public bool DetailsOnly
    {
        get => GetValue(DetailsOnlyProperty);
        set => SetValue(DetailsOnlyProperty, value);
    }


    private bool _attached;
    private Expander? _pythonExpander;
    private SelectableTextBlock? _pythonText;
    private Button? _pythonToggle;
    private TextBlock? _pythonError;
    private string? _pythonHeaderState;
    private bool _pythonWasClosed;
    private bool _pythonExpansionWasChosen;
    private bool _pythonPreviewExpanded;
    private bool _settingPythonExpansion;

    static MolaGptMarkupBlockView()
    {
        BlockProperty.Changed.AddClassHandler<MolaGptMarkupBlockView>((view, _) => view.Rebuild());
        DetailsOnlyProperty.Changed.AddClassHandler<MolaGptMarkupBlockView>((view, _) => view.Rebuild(recreate: true));
        MessageProperty.Changed.AddClassHandler<MolaGptMarkupBlockView>((view, change) =>
        {
            if (!view._attached) return;
            if (change.OldValue is MessageViewModel old) old.PropertyChanged -= view.OnMessageChanged;
            if (change.NewValue is MessageViewModel next) next.PropertyChanged += view.OnMessageChanged;
            view.Rebuild();
        });
    }

    public MolaGptMarkupBlockView()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        if (Message is { } message) message.PropertyChanged += OnMessageChanged;
        ActualThemeVariantChanged += OnThemeChanged;
        Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        _attached = false;
        if (Message is { } message) message.PropertyChanged -= OnMessageChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeChanged(object? sender, EventArgs e) => Rebuild(recreate: true);

    private void Rebuild(bool recreate = false)
    {
        if (!_attached) return;

        if (!recreate && _subagentBatch is not null && Block is { } current
            && ServerSubagents.Batch(current.Unit.Source) == _subagentBatch)
        {
            UpdateSubagentSummary();
            return;
        }
        _subagentBatch = null;
        _subagentLabel = null;

        if (!DetailsOnly && !recreate
            && Block is { Unit: { Kind: MarkupUnitKind.DsAnalysis } unit }
            && string.Equals(unit.Tag, "python", StringComparison.OrdinalIgnoreCase)
            && UpdatePythonAnalysis(unit))
        {
            IsVisible = true;
            return;
        }

        ClearPythonAnalysis();
        var block = Block;
        if (block is not null && Message?.ServerToolResults.TryGetValue(block.Unit.ToolCallId ?? block.Key, out var retry) == true)
            block = block with { Unit = retry };
        Content = block is not null ? DetailsOnly ? BuildDetails(block.Unit) : Build(block) : null;
        IsVisible = Content is not null;
    }

    private Control BuildDetails(MolaGptMarkupSplitter.MarkupUnit unit)
    {
        if (ServerSubagents.Batch(unit.Source) is not null) return BuildToolStatus(unit);
        if (unit.Kind == MarkupUnitKind.ImageErrorCard) unit = unit with { ErrorText = unit.Inner };
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        if (unit.Kind == MarkupUnitKind.DsAnalysis && ShouldRenderAnalysis(unit) && !string.IsNullOrWhiteSpace(unit.Inner))
            stack.Children.Add(new ScrollViewer
            {
                MaxHeight = 620,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new ItemsControl { ItemsSource = MessageDocumentParser.Parse(unit.Inner).Blocks }
            });
        if (unit.SearchChips is { Count: > 0 } chips)
        {
            var wrap = new WrapPanel();
            foreach (var chip in chips) wrap.Children.Add(BuildSearchChip(chip));
            stack.Children.Add(wrap);
        }
        if (unit.SteelMetaItems is { Count: > 0 } items)
        {
            var wrap = new WrapPanel();
            foreach (var item in items)
                wrap.Children.Add(Chip(new TextBlock { Text = item.Text, FontSize = 12, Foreground = Brush("Brush.Text.Secondary") }));
            stack.Children.Add(wrap);
        }
        AddToolDetails(stack, unit);
        return stack;
    }

    private Control? Build(MarkupUnitBlock block) => block.Unit.Kind switch
    {
        MarkupUnitKind.ToolStatus => BuildToolStatus(block.Unit),
        MarkupUnitKind.DsAnalysis when ShouldRenderAnalysis(block.Unit) => BuildAnalysis(block.Unit),
        MarkupUnitKind.DsAnalysis => BuildAbsorbedStatus(block.Unit),
        MarkupUnitKind.SteelStep => BuildSteelStep(block.Unit),
        MarkupUnitKind.ImagePendingSkeleton => BuildSimpleStatus("正在生成图片", "\uEB9F", false),
        MarkupUnitKind.ImageErrorCard => BuildSimpleStatus(
            string.IsNullOrWhiteSpace(block.Unit.Inner) ? "图片生成失败" : block.Unit.Inner!,
            "\uE7BA", true),
        _ => null
    };

    private Control BuildToolStatus(MolaGptMarkupSplitter.MarkupUnit unit)
    {
        if (ServerSubagents.Batch(unit.Source) is { } batch)
        {
            _subagentBatch = batch;
            _subagentLabel = new TextBlock { FontSize = 13, Foreground = Brush("Brush.Text.Muted"), VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            row.Children.Add(new TextBlock { Text = "\uE716", FontFamily = Font("Font.Icon"), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(_subagentLabel);
            var button = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Left };
            button.Classes.Add("toolchip");
            button.Click += (_, _) =>
            {
                if (this.FindAncestorOfType<TranscriptView>()?.DataContext is ChatViewModel chat)
                    chat.InspectServerSubagent(batch);
            };
            UpdateSubagentSummary();
            return button;
        }
        var isSearch = unit.Tag?.Contains("tool-search-blockquote", StringComparison.OrdinalIgnoreCase) == true;
        var title = string.IsNullOrWhiteSpace(unit.Inner)
            ? isSearch ? "正在联网搜索" : "工具运行中"
            : unit.Inner!;

        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(BuildHeader(
            DisplayLabel(unit, title),
            ToolIcon(unit, isSearch ? "\uE721" : "\uE90F"),
            StatusText(DisplayPhase(unit)),
            unit.ToolVariant == MolaGptMarkupSplitter.Variant.Error,
            unit.Metadata));
        AddToolDetails(stack, unit);

        if (isSearch && unit.SearchChips is { Count: > 0 } chips)
        {
            var wrap = new WrapPanel();
            foreach (var chip in chips)
                wrap.Children.Add(BuildSearchChip(chip));
            stack.Children.Add(wrap);
        }

        return Card(stack);
    }

    private void OnMessageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MessageViewModel.ServerSubagents)) UpdateSubagentSummary();
        if (e.PropertyName == nameof(MessageViewModel.IsStreaming)) Rebuild();
    }

    private void UpdateSubagentSummary()
    {
        if (_subagentLabel is null || _subagentBatch is null) return;
        var agents = (Message?.ServerSubagents?[_subagentBatch] as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
        var running = agents.Any(a => ServerSubagents.Text(a, "status") == "running");
        var completed = agents.Count(a => ServerSubagents.Text(a, "status") == "completed");
        var waiting = agents.Any(a => a["batch_waiting"]?.GetValue<bool>() == true) && Message?.IsStreaming == true;
        _subagentLabel.Text = waiting ? $"正在等待 {agents.Length} 个子代理" : agents.Length == 0 ? "子代理任务" : $"{agents.Length} 个子代理 · {(running ? "运行中" : $"{completed} 个已完成")}";
        Shimmer.SetIsActive(_subagentLabel, running || waiting);
    }

    /// <summary>
    /// The call's own card: the status line the splitter folded in
    /// (<see cref="MolaGptMarkupSplitter.MarkupUnit.StatusText"/>) becomes the
    /// subtitle, the analysis body the fold — so 输入 and 输出 live in the same
    /// card the header describes, instead of a card plus a separate rule-and-fold
    /// underneath it.
    /// </summary>
    private Control BuildAnalysis(MolaGptMarkupSplitter.MarkupUnit unit)
    {
        if (string.Equals(unit.Tag, "python", StringComparison.OrdinalIgnoreCase))
            return BuildPythonAnalysis(unit);

        var expander = new Expander
        {
            IsExpanded = !unit.IsClosed,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Header = BuildHeader(
                DisplayLabel(unit, AnalysisTitle(unit.Tag)),
                ToolIcon(unit, AnalysisIcon(unit.Tag)),
                StatusText(DisplayPhase(unit)),
                DisplayPhase(unit) == MolaGptMarkupSplitter.Variant.Error,
                unit.Metadata ?? (unit.ToolCallId is null ? unit.StatusText : null))
        };
        expander.Classes.Add("toolbody");

        if (!string.IsNullOrWhiteSpace(unit.Inner))
        {
            void LoadBody()
            {
                if (!expander.IsExpanded || expander.Content is not null) return;

                var body = new ItemsControl
                {
                    ItemsSource = MessageDocumentParser.Parse(unit.Inner).Blocks
                };
                expander.Content = new ScrollViewer
                {
                    Content = body,
                    MaxHeight = 620,
                    Margin = new Thickness(0, 10, 0, 0),
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                };
            }

            expander.PropertyChanged += (_, change) =>
            {
                if (change.Property == Expander.IsExpandedProperty) LoadBody();
            };
            LoadBody();
        }

        var card = new StackPanel { Spacing = 8 };
        card.Children.Add(expander);
        AddToolDetails(card, unit);
        return Card(card, maxWidth: 900);
    }

    private Control BuildPythonAnalysis(MolaGptMarkupSplitter.MarkupUnit unit)
    {
        var expander = new Expander
        {
            IsExpanded = !unit.IsClosed,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        expander.Classes.Add("toolbody");

        var text = new SelectableTextBlock
        {
            FontFamily = Font("Font.Mono"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            ClipToBounds = true
        };
        var toggle = new Button { HorizontalAlignment = HorizontalAlignment.Left };
        toggle.Classes.Add("rawtoggle");
        toggle.Click += (_, _) =>
        {
            _pythonPreviewExpanded = !_pythonPreviewExpanded;
            UpdatePythonPayload(text.Text);
        };

        var payload = new StackPanel { Spacing = 6 };
        payload.Children.Add(text);
        payload.Children.Add(toggle);
        var fold = new Border { Child = payload, Margin = new Thickness(0, 10, 0, 0) };
        fold.Classes.Add("rawfold");
        expander.Content = fold;

        _pythonExpander = expander;
        _pythonText = text;
        _pythonToggle = toggle;
        _pythonError = new TextBlock { FontSize = 12, Foreground = Brush("Brush.Error"), TextWrapping = TextWrapping.Wrap };
        _pythonWasClosed = unit.IsClosed;
        UpdatePythonPayload(PythonPreview(unit.Inner));
        UpdatePythonHeader(unit);

        expander.PropertyChanged += (_, change) =>
        {
            if (change.Property == Expander.IsExpandedProperty && !_settingPythonExpansion)
                _pythonExpansionWasChosen = true;
        };

        var card = new StackPanel { Spacing = 8 };
        card.Children.Add(expander);
        card.Children.Add(_pythonError);
        return Card(card, maxWidth: 900);
    }

    private bool UpdatePythonAnalysis(MolaGptMarkupSplitter.MarkupUnit unit)
    {
        if (_pythonExpander is null || _pythonText is null || _pythonToggle is null) return false;

        UpdatePythonPayload(PythonPreview(unit.Inner));
        UpdatePythonHeader(unit);

        if (!_pythonExpansionWasChosen && !_pythonWasClosed && unit.IsClosed)
        {
            _settingPythonExpansion = true;
            _pythonExpander.IsExpanded = false;
            _settingPythonExpansion = false;
        }

        _pythonWasClosed = unit.IsClosed;
        return true;
    }

    private void UpdatePythonPayload(string? value)
    {
        if (_pythonText is null || _pythonToggle is null) return;

        var text = value ?? string.Empty;
        _pythonText.Text = text;
        _pythonText.MaxHeight = _pythonPreviewExpanded ? double.PositiveInfinity : PythonPreviewHeight;

        var lines = string.IsNullOrEmpty(text) ? 0 : text.Count(c => c == '\n') + 1;
        _pythonToggle.IsVisible = lines > PythonPreviewLines;
        _pythonToggle.Content = _pythonPreviewExpanded ? "收起" : $"显示全部 {lines} 行";
    }

    private void UpdatePythonHeader(MolaGptMarkupSplitter.MarkupUnit unit)
    {
        if (_pythonExpander is null) return;

        if (_pythonError is not null)
        {
            _pythonError.Text = unit.ErrorText;
            _pythonError.IsVisible = !string.IsNullOrWhiteSpace(unit.ErrorText);
        }
        var state = string.Join('\n', unit.IsClosed, unit.AnalysisPhase, unit.StatusText, DisplayPhase(unit), unit.Metadata);
        if (string.Equals(_pythonHeaderState, state, StringComparison.Ordinal)) return;

        _pythonHeaderState = state;
        _pythonExpander.Header = BuildHeader(
            DisplayLabel(unit, AnalysisTitle(unit.Tag)),
            ToolIcon(unit, AnalysisIcon(unit.Tag)),
            StatusText(DisplayPhase(unit)),
            DisplayPhase(unit) == MolaGptMarkupSplitter.Variant.Error,
            unit.Metadata ?? (unit.ToolCallId is null ? unit.StatusText : null));
    }

    private void ClearPythonAnalysis()
    {
        _pythonExpander = null;
        _pythonText = null;
        _pythonToggle = null;
        _pythonError = null;
        _pythonHeaderState = null;
        _pythonWasClosed = false;
        _pythonExpansionWasChosen = false;
        _pythonPreviewExpanded = false;
        _settingPythonExpansion = false;
    }

    private static string PythonPreview(string? inner)
    {
        if (string.IsNullOrWhiteSpace(inner)) return string.Empty;

        var text = inner.Trim();
        var fence = text.IndexOf("```", StringComparison.Ordinal);
        if (fence < 0) return text;

        var bodyStart = text.IndexOf('\n', fence);
        if (bodyStart < 0) return string.Empty;
        bodyStart++;

        var bodyEnd = text.LastIndexOf("\n```", StringComparison.Ordinal);
        if (bodyEnd < bodyStart) bodyEnd = text.Length;
        return text[bodyStart..bodyEnd].TrimEnd('\r', '\n');
    }

    /// <summary>
    /// An analysis type this view does not draw (image-gen, image-analyze, …)
    /// still carries the status line the splitter folded into it, so the status
    /// card is drawn on its own rather than disappearing with the body.
    /// </summary>
    private Control? BuildAbsorbedStatus(MolaGptMarkupSplitter.MarkupUnit unit)
    {
        if (string.IsNullOrWhiteSpace(unit.StatusText)) return null;
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(BuildHeader(
                DisplayLabel(unit, unit.StatusText!),
                ToolIcon(unit, AnalysisIcon(unit.Tag)),
                StatusText(DisplayPhase(unit)),
                DisplayPhase(unit) == MolaGptMarkupSplitter.Variant.Error,
                unit.Metadata));
        AddToolDetails(stack, unit);
        return Card(stack);
    }

    private Control BuildSteelStep(MolaGptMarkupSplitter.MarkupUnit unit)
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(BuildHeader(
            DisplayLabel(unit, string.IsNullOrWhiteSpace(unit.Inner) ? "执行步骤" : unit.Inner!),
            ToolIcon(unit, "\uE774"),
            StatusText(DisplayPhase(unit)),
            unit.ToolVariant == MolaGptMarkupSplitter.Variant.Error,
            unit.Metadata));
        AddToolDetails(stack, unit);

        if (unit.SteelMetaItems is { Count: > 0 } items)
        {
            var wrap = new WrapPanel();
            foreach (var item in items)
            {
                wrap.Children.Add(Chip(new TextBlock
                {
                    Text = item.Text,
                    FontSize = 12,
                    Foreground = Brush("Brush.Text.Secondary")
                }));
            }
            stack.Children.Add(wrap);
        }

        return Card(stack);
    }

    private Control BuildSimpleStatus(string title, string icon, bool error) =>
        Card(BuildHeader(title, icon, error ? "出错" : "运行中", error));

    private Grid BuildHeader(string title, string icon, string status, bool error, string? subtitle = null)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("32,10,*,Auto") };

        var iconTile = new Border
        {
            Width = 32,
            Height = 32,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Brush(error ? "Brush.Danger.Surface" : "Brush.Primary.Tint"),
            Child = new TextBlock
            {
                Text = icon,
                FontFamily = Font("Font.Icon"),
                FontSize = 14,
                Foreground = Brush(error ? "Brush.Danger.Foreground" : "Brush.Primary.Text"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        }.WithRadius("Radius.Sm");
        grid.Children.Add(iconTile);

        var titles = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("Brush.Text.Primary")
        };
        Shimmer.SetIsActive(titleText, status == "运行中");
        titles.Children.Add(titleText);

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            titles.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                Foreground = Brush("Brush.Text.Muted")
            });
        }
        else
        {
            // One line of text next to a 32px tile centres better than it aligns.
            iconTile.VerticalAlignment = VerticalAlignment.Center;
        }

        Grid.SetColumn(titles, 2);
        grid.Children.Add(titles);

        var statusText = new TextBlock
        {
            Text = status,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush(error ? "Brush.Danger.Foreground" : "Brush.Text.Muted")
        };
        var statusChip = new Border
        {
            Background = Brush(error ? "Brush.Danger.Surface" : "Brush.Primary.Tint"),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8, 2),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = statusText
        };
        Grid.SetColumn(statusChip, 3);
        grid.Children.Add(statusChip);

        return grid;
    }

    private Control BuildSearchChip(MolaGptMarkupSplitter.ToolSearchChip chip)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(new TextBlock
        {
            Text = "\uE721",
            FontFamily = Font("Font.Icon"),
            FontSize = 10,
            Opacity = 0.65,
            VerticalAlignment = VerticalAlignment.Center
        });
        row.Children.Add(new TextBlock
        {
            Text = chip.Text,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        });

        foreach (var badge in chip.Badges)
        {
            row.Children.Add(new TextBlock
            {
                Text = badge,
                FontSize = 11,
                Foreground = Brush("Brush.Text.Muted"),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        return Chip(row);
    }

    private Border Chip(Control child) => new Border
    {
        Background = Brush("Brush.Bg.Tertiary"),
        BorderBrush = Brush("Brush.Border.Subtle"),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(8, 4),
        Margin = new Thickness(0, 0, 6, 6),
        Child = child
    }.WithRadius("Radius.Sm");

    private Border Card(Control child, double maxWidth = 720) => new Border
    {
        Background = Brush("Brush.Bg.Primary"),
        BorderBrush = Brush("Brush.Border"),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(16, 14),
        Margin = new Thickness(0, 8),
        MaxWidth = maxWidth,
        HorizontalAlignment = HorizontalAlignment.Left,
        Child = child
    }.WithRadius("Radius.Md");

    private static bool ShouldRenderAnalysis(MolaGptMarkupSplitter.MarkupUnit unit) =>
        unit.Tag?.ToLowerInvariant() is "python" or "mcp" or "image-action" or "code-search";

    private static string AnalysisTitle(string? type) => type?.ToLowerInvariant() switch
    {
        "python" => "分析过程",
        "mcp" => "连接器调用",
        "image-action" => "图片处理",
        "code-search" => "项目代码检索",
        _ => "工具过程"
    };

    private static string AnalysisIcon(string? type) => type?.ToLowerInvariant() switch
    {
        "python" => "\uE943",
        "mcp" => "\uE8F1",
        "image-action" => "\uEB9F",
        "code-search" => "\uE721",
        _ => "\uE90F"
    };

    private static string StatusText(MolaGptMarkupSplitter.Variant variant) => variant switch
    {
        MolaGptMarkupSplitter.Variant.Completed or MolaGptMarkupSplitter.Variant.Success => "已完成",
        MolaGptMarkupSplitter.Variant.Error => "出错",
        MolaGptMarkupSplitter.Variant.Info => "信息",
        MolaGptMarkupSplitter.Variant.Cancelled => "已停止",
        _ => "运行中"
    };

    private MolaGptMarkupSplitter.Variant DisplayPhase(MolaGptMarkupSplitter.MarkupUnit unit)
    {
        if (unit.ToolCallId is not null)
        {
            if (Message?.IsStreaming == true && unit.PresentationPending) return MolaGptMarkupSplitter.Variant.Analyzing;
            if (Message is { IsStreaming: false } && unit.ToolVariant == MolaGptMarkupSplitter.Variant.Analyzing)
                return MolaGptMarkupSplitter.Variant.Cancelled;
            return unit.ToolVariant;
        }
        if (unit.Kind != MarkupUnitKind.DsAnalysis) return unit.ToolVariant;
        return unit.AnalysisPhase switch
        {
            "error" => MolaGptMarkupSplitter.Variant.Error,
            "cancelled" => MolaGptMarkupSplitter.Variant.Cancelled,
            _ => unit.IsClosed ? MolaGptMarkupSplitter.Variant.Completed : MolaGptMarkupSplitter.Variant.Analyzing
        };
    }

    private string DisplayLabel(MolaGptMarkupSplitter.MarkupUnit unit, string fallback) =>
        Message is { IsStreaming: false } && unit.ToolCallId is not null && unit.ToolVariant == MolaGptMarkupSplitter.Variant.Analyzing
            ? "操作已停止"
            : Message?.IsStreaming == true && unit.PresentationPending ? unit.RunningText ?? fallback : unit.StatusText ?? fallback;

    internal static string ToolIcon(MolaGptMarkupSplitter.MarkupUnit unit, string fallback) => unit.ToolIcon switch
    {
        "book" => "\uE736", "search" or "code-search" => "\uE721", "code" => "\uE943",
        "eye" => "\uE890", "crop" => "\uE7A8", "image" => "\uEB9F", "skill" => "\uE734",
        "memory" => "\uE8F1", "erase" => "\uE74D", "import" => "\uE8B5", "web" => "\uE774",
        "camera" => "\uE722", "download" => "\uE896", "click" => "\uE8B0", "list" => "\uE8FD",
        "pdf" => "\uEA90", "ppt" or "slides" => "\uE7F4", "file" => "\uE8A5", _ => fallback
    };

    private void AddToolDetails(StackPanel stack, MolaGptMarkupSplitter.MarkupUnit unit)
    {
        if (!string.IsNullOrWhiteSpace(unit.ErrorText))
            stack.Children.Add(new TextBlock { Text = unit.ErrorText, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brush("Brush.Error") });
        AddToolActions(stack, unit);
    }

    private void AddToolActions(StackPanel stack, MolaGptMarkupSplitter.MarkupUnit unit)
    {
        if (unit.UndoId is null && unit.RetryTicket is null && unit.FileTicket is null) return;
        var label = unit.UndoId is not null ? "撤销" : unit.RetryTicket is not null ? "重试" : "下载文件";
        var streamingUndo = unit.UndoId is not null && Message?.IsStreaming == true;
        var button = new Button
        {
            Content = label,
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = !streamingUndo
        };
        if (streamingUndo) ToolTip.SetTip(button, "生成完成后可撤销");
        var error = new TextBlock { FontSize = 12, Foreground = Brush("Brush.Error"), TextWrapping = TextWrapping.Wrap };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            error.Text = null;
            try
            {
                var actions = (ServerToolActions)Application.Current!.Resources["ServerToolActions"]!;
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                if (unit.UndoId is { } undoId)
                {
                    var message = Message ?? throw new InvalidOperationException("当前消息状态不可用");
                    if (message.IsStreaming) throw new InvalidOperationException("生成完成后可撤销");
                    var chat = this.FindAncestorOfType<TranscriptView>()?.DataContext as ChatViewModel
                        ?? throw new InvalidOperationException("无法定位当前对话");
                    var conversationId = chat.ConversationId;
                    var toolCallId = unit.ToolCallId;
                    if (string.IsNullOrWhiteSpace(conversationId) || string.IsNullOrWhiteSpace(toolCallId))
                        throw new InvalidOperationException("缺少撤销所需的对话标识");
                    button.Content = "正在撤销";
                    await chat.SaveToolResultAsync(conversationId, message,
                        await actions.UndoMemoryAsync(undoId, toolCallId, unit.ToolIcon, timeout.Token));
                }
                else if (unit.RetryTicket is { } ticket)
                {
                    button.Content = "正在重试";
                    var html = await actions.RetryAsync(ticket, timeout.Token);
                    var result = MolaGptMarkupSplitter.Split(html).Single(u => u.Kind != MarkupUnitKind.Markdown && u.ToolCallId == unit.ToolCallId)
                        with { PresentationPending = false };
                    Message!.ServerToolResults[unit.ToolCallId ?? Block!.Key] = result;
                    if (DataContext is ToolRow row) row.UpdateMarkupResult(result);
                    Rebuild(recreate: true);
                }
                else
                {
                    var file = await TopLevel.GetTopLevel(this)!.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                    { Title = "保存文件", SuggestedFileName = unit.Filename, FileTypeChoices = [FilePickerFileTypes.All] });
                    if (file is null) return;
                    await using var stream = await file.OpenWriteAsync();
                    await actions.DownloadAsync(unit.FileTicket!, stream, timeout.Token);
                }
            }
            catch (Exception ex) { error.Text = ex.Message; }
            finally
            {
                button.IsEnabled = !(unit.UndoId is not null && Message?.IsStreaming == true);
                button.Content = label;
            }
        };
        stack.Children.Add(button);
        stack.Children.Add(error);
    }

    private IBrush? Brush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    private FontFamily Font(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is FontFamily family
            ? family
            : FontFamily.Default;
}
