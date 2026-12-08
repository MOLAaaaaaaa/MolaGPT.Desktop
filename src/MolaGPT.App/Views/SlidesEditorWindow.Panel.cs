using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

/// <summary>Properties panel. Sections, fields and edit rules mirror the web editor's panel.ts.</summary>
internal sealed partial class SlidesEditorWindow
{
    private static readonly (string Value, string Label)[] Fonts =
        [("Noto Sans SC", "思源黑体"), ("Noto Serif SC", "思源宋体"), ("LXGW WenKai", "霞鹜文楷"), ("Inter", "Inter")];
    private static readonly (string, string)[] Geometry =
    [
        ("rect", "矩形"), ("roundRect", "圆角矩形"), ("ellipse", "椭圆"), ("triangle", "三角形"), ("rightTriangle", "直角三角形"),
        ("diamond", "菱形"), ("parallelogram", "平行四边形"), ("trapezoid", "梯形"), ("pentagon", "五边形"), ("hexagon", "六边形"),
        ("octagon", "八边形"), ("star5", "五角星"), ("chevron", "V 形箭头"), ("homePlate", "五边形箭头"),
        ("rightArrow", "右箭头"), ("leftArrow", "左箭头"), ("upArrow", "上箭头"), ("downArrow", "下箭头"),
    ];
    private static readonly (string, string)[] ChartTypes = [("column", "柱形图"), ("bar", "条形图"), ("line", "折线图"), ("area", "面积图"), ("pie", "饼图"), ("doughnut", "环形图")];
    private static readonly (string, string)[] Arrows = [("none", "无"), ("triangle", "三角"), ("arrow", "箭头"), ("oval", "圆点"), ("diamond", "菱形")];
    private static readonly (string, string)[] Dashes = [("solid", "实线"), ("dash", "虚线"), ("dot", "点线"), ("dashDot", "点划线")];
    private static readonly (string, string)[] LineHeights = [("", "单倍"), ("1.0", "1.0"), ("1.3", "1.3"), ("1.5", "1.5"), ("1.8", "1.8"), ("2.0", "2.0")];
    private static readonly string[] CommonColors =
    [
        "#000000", "#1F2937", "#475569", "#94A3B8", "#CBD5E1", "#E5E7EB", "#F8FAFC", "#FFFFFF",
        "#DC2626", "#EA580C", "#F59E0B", "#16A34A", "#0F766E", "#2563EB", "#7C3AED", "#DB2777",
    ];

    /// <summary>The style shared by the whole text: the first paragraph's first run over body and theme defaults.</summary>
    private sealed record TextStyle(double Size, string Color, bool Bold, bool Italic, bool Underline, bool Strike,
        string FontEa, string FontLatin, string Align, string Valign, double? LineHeight, string Bullet)
    {
        public static TextStyle Of(JsonObject deck, JsonObject body)
        {
            var p = body["paragraphs"]?.AsArray().OfType<JsonObject>().FirstOrDefault();
            var run = p?["runs"]?.AsArray().OfType<JsonObject>().FirstOrDefault();
            JsonNode? Get(string key) => run?[key] ?? p?["style"]?[key] ?? body["style"]?[key];
            var theme = deck["theme"];
            return new(Num(Get("size"), 18), (string?)Get("color") ?? (string?)theme?["textColor"] ?? "#000000",
                (bool?)Get("bold") ?? false, (bool?)Get("italic") ?? false, (bool?)Get("underline") ?? false, (bool?)Get("strike") ?? false,
                (string?)Get("fontEa") ?? (string?)theme?["fontEa"] ?? "Noto Sans SC", (string?)Get("fontLatin") ?? (string?)theme?["fontLatin"] ?? "Noto Sans SC",
                (string?)p?["align"] ?? "left", (string?)body["valign"] ?? "top",
                p?["lineHeight"] is { } lh ? Num(lh) : null, (string?)p?["bullet"]?["type"] ?? "none");
        }
    }

    private void BuildProperties()
    {
        _panel.Children.Clear();
        if (!_doc.Loaded) return;
        if (_activity != null) { BuildActivity(); return; }
        if (!Editable)
        {
            if (!_doc.CanEdit && (string?)Page["notes"] is { Length: > 0 } notes)
                _panel.Children.Add(Section("演讲者备注", new TextBlock { Text = notes, TextWrapping = TextWrapping.Wrap, FontSize = 12.5 }));
            return;
        }
        var selected = SelectedElements;
        if (selected.Count == 0) BuildPageSections();
        else if (selected.Count > 1) BuildMultiSection(selected.Count);
        else BuildElementSections(selected[0]);
    }

    private void BuildPageSections()
    {
        var slide = Page;
        var theme = _doc.Deck["theme"]!.AsObject();
        var background = slide["background"] as JsonObject;
        var tools = new List<Control>();
        if (background != null) tools.Add(Tool("跟随主题", () => Edit(() => Page.Remove("background"))));
        if ((string?)background?["type"] == "gradient") tools.Add(Note("当前为渐变背景"));
        _panel.Children.Add(Section("页面",
            Grid2(FieldBox("背景颜色", ColorButton((string?)background?["color"] ?? (string?)theme["background"],
                v => Edit(() => Page["background"] = new JsonObject { ["type"] = "solid", ["color"] = v }, "slide.bg")))),
            Tools(tools.ToArray())));
        _panel.Children.Add(Section("主题", Grid2(
            Wide(FieldBox("中文字体", Select((string?)theme["fontEa"], Fonts, v => Edit(() => _doc.Deck["theme"]!["fontEa"] = v)))),
            Wide(FieldBox("西文字体", Select((string?)theme["fontLatin"], Fonts, v => Edit(() => _doc.Deck["theme"]!["fontLatin"] = v)))),
            FieldBox("文字颜色", ColorButton((string?)theme["textColor"], v => Edit(() => _doc.Deck["theme"]!["textColor"] = v, "theme.textColor"))),
            FieldBox("页面背景", ColorButton((string?)theme["background"], v => Edit(() => _doc.Deck["theme"]!["background"] = v, "theme.background"))))));
    }

    private void BuildMultiSection(int count)
    {
        var rows = new List<Control>
        {
            Tools(Tool("左对齐", () => Align("left")), Tool("水平居中", () => Align("hcenter")), Tool("右对齐", () => Align("right"))),
            Tools(Tool("顶端对齐", () => Align("top")), Tool("垂直居中", () => Align("vmiddle")), Tool("底端对齐", () => Align("bottom"))),
        };
        if (count > 2) rows.Add(Tools(Tool("水平分布", () => Distribute(true)), Tool("垂直分布", () => Distribute(false))));
        rows.Add(Tools(Tool("复制", DuplicateSelection), Tool("删除", DeleteSelection)));
        _panel.Children.Add(Section($"已选择 {count} 个元素", rows.ToArray()));
    }

    private void BuildElementSections(JsonObject el)
    {
        var type = (string?)el["type"];
        if (type != "line")
        {
            var b = Box(el);
            _panel.Children.Add(Section("位置与大小", Grid2(
                FieldBox("X", Number(b.X, v => EditElement(e => SetBox(e, Box(e).WithX(v))), "el.x")),
                FieldBox("Y", Number(b.Y, v => EditElement(e => SetBox(e, Box(e).WithY(v))), "el.y")),
                FieldBox("宽", Number(b.Width, v => EditElement(e => SetBox(e, Box(e).WithWidth(Math.Max(1, v)))), "el.w")),
                FieldBox("高", Number(b.Height, v => EditElement(e => SetBox(e, Box(e).WithHeight(Math.Max(1, v)))), "el.h")),
                FieldBox("旋转", Number(Num(el["rotation"]), v => EditElement(e =>
                {
                    var r = ((v % 360) + 360) % 360;
                    if (r == 0) e.Remove("rotation"); else e["rotation"] = r;
                }), "el.rotation")))));
        }
        if (type is "text" or "shape") BuildTextSection(el, type == "shape");
        if (type == "shape")
        {
            var geometry = (string?)el["geometry"] ?? "rect";
            var fields = new List<Control> { Wide(FieldBox("类型", Select(geometry, Geometry, v => EditElement(e => e["geometry"] = v)))) };
            if (geometry == "roundRect")
                fields.Add(FieldBox("圆角", Number(Num(el["radius"], Math.Min(Num(el["w"]), Num(el["h"])) * 0.1667), v => EditElement(e => e["radius"] = Math.Max(0, v)), "shape.radius")));
            _panel.Children.Add(Section("形状", Grid2(fields.ToArray())));
        }
        if (type is "text" or "shape") { BuildFillSection(el); BuildStrokeSection(el); }
        if (type == "image")
        {
            _panel.Children.Add(Section("图片",
                Tools(Tool("替换图片", () => _ = Guard(ReplaceImageAsync))),
                Grid2(
                    Wide(FieldBox("适应方式", Select((string?)el["fit"] ?? "cover", [("cover", "裁切填满"), ("contain", "完整显示"), ("stretch", "拉伸")], v => EditElement(e => e["fit"] = v)))),
                    FieldBox("圆角", Number(Num(el["radius"]), v => EditElement(e => { if (v > 0) e["radius"] = v; else e.Remove("radius"); }), "image.radius")),
                    FieldBox("不透明度", Number(Math.Round(Num(el["alpha"], 1) * 100), v => EditElement(e =>
                    {
                        var a = Math.Clamp(v / 100, 0, 1);
                        if (a < 1) e["alpha"] = a; else e.Remove("alpha");
                    }), "image.alpha")))));
            BuildStrokeSection(el);
        }
        if (type == "line")
        {
            var stroke = el["stroke"] as JsonObject ?? new JsonObject { ["color"] = "#000000", ["width"] = 1 };
            _panel.Children.Add(Section("线条", Grid2(
                FieldBox("颜色", ColorButton((string?)stroke["color"], v => EditElement(e => Stroke(e)["color"] = v), "line.color")),
                FieldBox("线宽", Number(Num(stroke["width"], 1), v => EditElement(e => Stroke(e)["width"] = Math.Max(0.25, v)), "line.width")),
                Wide(FieldBox("线型", Select((string?)stroke["dash"] ?? "solid", Dashes, v => EditElement(e => Stroke(e)["dash"] = v)))),
                FieldBox("起点", Select((string?)el["startArrow"] ?? "none", Arrows, v => EditElement(e => e["startArrow"] = v))),
                FieldBox("终点", Select((string?)el["endArrow"] ?? "none", Arrows, v => EditElement(e => e["endArrow"] = v))))));
        }
        if (type == "table") BuildTableSection(el);
        if (type == "chart") BuildChartSection(el);
        _panel.Children.Add(Section("排列",
            Tools(Tool("置于顶层", () => Arrange("front")), Tool("上移一层", () => Arrange("forward")), Tool("下移一层", () => Arrange("backward")), Tool("置于底层", () => Arrange("back"))),
            Tools(Tool("复制", DuplicateSelection), Tool("删除", DeleteSelection))));
    }

    private static JsonObject Stroke(JsonObject el)
    {
        if (el["stroke"] is not JsonObject stroke) el["stroke"] = stroke = new JsonObject { ["color"] = "#000000", ["width"] = 1 };
        return stroke;
    }

    private void BuildTextSection(JsonObject el, bool optional)
    {
        if (el["text"] is not JsonObject body)
        {
            if (optional) _panel.Children.Add(Section("文字", Tools(Tool("添加文字", () => EditElement(e =>
                e["text"] = new JsonObject
                {
                    ["paragraphs"] = new JsonArray(new JsonObject { ["runs"] = new JsonArray(new JsonObject { ["text"] = "输入文字" }), ["align"] = "center" }),
                    ["valign"] = "middle",
                })))));
            return;
        }
        var t = TextStyle.Of(_doc.Deck, body);
        _panel.Children.Add(Section("文字",
            Grid2(
                Wide(FieldBox("中文字体", Select(t.FontEa, Fonts, v => EditText(b => SetTextStyle(b, "fontEa", v))))),
                Wide(FieldBox("西文字体", Select(t.FontLatin, Fonts, v => EditText(b => SetTextStyle(b, "fontLatin", v))))),
                FieldBox("字号", Number(t.Size, v => StyleText("size", Math.Clamp(v, 6, 200)), "text.size")),
                FieldBox("颜色", ColorButton(t.Color, v => StyleText("color", v), "text.color"))),
            Tools(
                Toggle("B", "加粗", t.Bold, on => StyleText("bold", on), FontWeight.Bold),
                Toggle("I", "斜体", t.Italic, on => StyleText("italic", on), style: FontStyle.Italic),
                Toggle("U", "下划线", t.Underline, on => StyleText("underline", on), decorations: TextDecorations.Underline),
                Toggle("S", "删除线", t.Strike, on => StyleText("strike", on), decorations: TextDecorations.Strikethrough)),
            Tools(
                Toggle("左", "左对齐", t.Align == "left", _ => EditText(b => SetParagraphs(b, p => p["align"] = "left"))),
                Toggle("中", "居中", t.Align == "center", _ => EditText(b => SetParagraphs(b, p => p["align"] = "center"))),
                Toggle("右", "右对齐", t.Align == "right", _ => EditText(b => SetParagraphs(b, p => p["align"] = "right"))),
                Toggle("两端", "两端对齐", t.Align == "justify", _ => EditText(b => SetParagraphs(b, p => p["align"] = "justify")))),
            Tools(
                Toggle("顶部", null, t.Valign == "top", _ => EditText(b => b["valign"] = "top")),
                Toggle("中部", null, t.Valign == "middle", _ => EditText(b => b["valign"] = "middle")),
                Toggle("底部", null, t.Valign == "bottom", _ => EditText(b => b["valign"] = "bottom"))),
            Grid2(
                FieldBox("行距", Select(t.LineHeight?.ToString("0.0", CultureInfo.InvariantCulture) ?? "", LineHeights, v => EditText(b => SetParagraphs(b, p =>
                {
                    if (v.Length > 0) p["lineHeight"] = double.Parse(v, CultureInfo.InvariantCulture); else p.Remove("lineHeight");
                })))),
                FieldBox("项目符号", Select(t.Bullet, [("none", "无"), ("bullet", "圆点"), ("number", "编号")], v => EditText(b => SetParagraphs(b, p =>
                {
                    if (v == "none") p.Remove("bullet"); else p["bullet"] = new JsonObject { ["type"] = v };
                })))))));
    }

    private void BuildFillSection(JsonObject el)
    {
        var fill = el["fill"] as JsonObject;
        var solid = (string?)fill?["type"] == "solid" ? fill : null;
        var label = fill == null ? "无填充" : (string?)fill["type"] == "gradient" ? "渐变" : "";
        var tools = new List<Control> { Toggle("无填充", null, fill == null, _ => EditElement(e => e.Remove("fill"))) };
        if (label.Length > 0 && fill != null) tools.Add(Note("当前为" + label));
        JsonObject Solid(JsonObject e) => (string?)e["fill"]?["type"] == "solid" ? e["fill"]!.AsObject()
            : (JsonObject)(e["fill"] = new JsonObject { ["type"] = "solid", ["color"] = "#FFFFFF" });
        _panel.Children.Add(Section("填充",
            Grid2(
                FieldBox("颜色", ColorButton((string?)solid?["color"] ?? "#FFFFFF", v => EditElement(e => Solid(e)["color"] = v), "fill.color")),
                FieldBox("不透明度", Number(Math.Round(Num(solid?["alpha"], 1) * 100), v => EditElement(e =>
                {
                    var a = Math.Clamp(v / 100, 0, 1);
                    if (a < 1) Solid(e)["alpha"] = a; else Solid(e).Remove("alpha");
                }), "fill.alpha"))),
            Tools(tools.ToArray())));
    }

    private void BuildStrokeSection(JsonObject el)
    {
        var stroke = el["stroke"] as JsonObject;
        JsonObject Current(JsonObject e) => e["stroke"] as JsonObject ?? (JsonObject)(e["stroke"] = new JsonObject { ["color"] = "#94A3B8", ["width"] = 1 });
        _panel.Children.Add(Section("边框", Grid2(
            FieldBox("颜色", ColorButton((string?)stroke?["color"] ?? "#94A3B8", v => EditElement(e => Current(e)["color"] = v), "stroke.color")),
            FieldBox("线宽", Number(Num(stroke?["width"]), v => EditElement(e => { if (v > 0) Current(e)["width"] = v; else e.Remove("stroke"); }), "stroke.width")),
            Wide(FieldBox("线型", Select((string?)stroke?["dash"] ?? "solid", Dashes, v => EditElement(e => { if (e["stroke"] is JsonObject s) s["dash"] = v; })))))));
    }

    private void BuildTableSection(JsonObject el)
    {
        var rows = el["rows"]!.AsArray().OfType<JsonObject>().ToList();
        var spans = rows.Any(r => r["cells"]!.AsArray().OfType<JsonObject>().Any(c => Num(c["colspan"], 1) > 1 || Num(c["rowspan"], 1) > 1));
        var border = el["border"] as JsonObject;
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        var columns = el["columns"]!.AsArray().Count;
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (var r = 0; r < rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var cells = rows[r]["cells"]!.AsArray().OfType<JsonObject>().ToList();
            for (int i = 0, column = 0; i < cells.Count && column < columns; i++)
            {
                var cell = cells[i];
                var (row, index) = (r, i);
                var text = string.Join("\n", cell["text"]?["paragraphs"]?.AsArray().OfType<JsonObject>().Select(ParagraphText) ?? []);
                var box = new TextBox { Classes = { "se-input" }, Text = text, AcceptsReturn = true, MinHeight = 30, FontSize = 12 };
                box.PropertyChanged += (_, e) =>
                {
                    if (e.Property != TextBox.TextProperty || _building) return;
                    var value = (box.Text ?? "").Replace("\r\n", "\n");
                    EditElement(t => SetCellText(t, row, index, value), $"table.cell:{row}:{index}");
                };
                Grid.SetRow(box, r); Grid.SetColumn(box, column);
                var span = (int)Num(cell["colspan"], 1);
                Grid.SetColumnSpan(box, Math.Max(1, span)); Grid.SetRowSpan(box, Math.Max(1, (int)Num(cell["rowspan"], 1)));
                grid.Children.Add(box);
                column += Math.Max(1, span);
            }
        }
        _panel.Children.Add(Section("表格",
            Tools(Tool("加一行", () => EditElement(TableAddRow)), Tool("删一行", () => EditElement(t => { if (rows.Count > 1 && !spans) TableRemoveRow(t); })),
                Tool("加一列", () => EditElement(t => { if (!spans) TableAddColumn(t); })), Tool("删一列", () => EditElement(t => { if (columns > 1 && !spans) TableRemoveColumn(t); }))),
            Grid2(
                FieldBox("边框颜色", ColorButton((string?)border?["color"] ?? "#CBD5E1", v => EditElement(t =>
                {
                    var b = t["border"] as JsonObject ?? (JsonObject)(t["border"] = new JsonObject { ["width"] = 1 });
                    if (Num(b["width"]) <= 0) b["width"] = 1;
                    b["color"] = v;
                }), "table.borderColor")),
                FieldBox("边框线宽", Number(Num(border?["width"]), v => EditElement(t =>
                {
                    if (v > 0) { var b = t["border"] as JsonObject ?? (JsonObject)(t["border"] = new JsonObject { ["color"] = "#CBD5E1" }); b["width"] = v; }
                    else t.Remove("border");
                }), "table.borderWidth"))),
            grid));
    }

    private static void SetCellText(JsonObject table, int row, int index, string value)
    {
        if (table["rows"]?[row]?["cells"]?[index] is not JsonObject cell) return;
        var template = cell["text"]?["paragraphs"]?.AsArray().OfType<JsonObject>().FirstOrDefault();
        var run0 = template?["runs"]?.AsArray().OfType<JsonObject>().FirstOrDefault();
        var paragraphs = new JsonArray();
        foreach (var line in value.Split('\n'))
        {
            var paragraph = template == null ? new JsonObject() : (JsonObject)template.DeepClone();
            var run = run0 == null ? new JsonObject() : (JsonObject)run0.DeepClone();
            run["text"] = line;
            paragraph["runs"] = line.Length == 0 ? new JsonArray() : new JsonArray(run);
            paragraphs.Add(paragraph);
        }
        var text = cell["text"] as JsonObject ?? new JsonObject();
        text["paragraphs"] = paragraphs;
        cell["text"] = text;
    }

    private static void TableAddRow(JsonObject t)
    {
        var rows = t["rows"]!.AsArray();
        var last = rows[^1]!.AsObject();
        var first = last["cells"]!.AsArray().OfType<JsonObject>().FirstOrDefault();
        var cells = new JsonArray();
        foreach (var _ in t["columns"]!.AsArray())
        {
            var cell = new JsonObject();
            if (first?["text"] is JsonObject text)
            {
                var copy = (JsonObject)text.DeepClone();
                var paragraph = copy["paragraphs"]?.AsArray().OfType<JsonObject>().FirstOrDefault() is { } p ? (JsonObject)p.DeepClone() : new JsonObject();
                paragraph["runs"] = new JsonArray();
                copy["paragraphs"] = new JsonArray(paragraph);
                cell["text"] = copy;
            }
            cells.Add(cell);
        }
        rows.Add(new JsonObject { ["height"] = Num(last["height"]), ["cells"] = cells });
        t["h"] = Num(t["h"]) + Num(last["height"]);
    }

    private static void TableRemoveRow(JsonObject t)
    {
        var rows = t["rows"]!.AsArray();
        t["h"] = Num(t["h"]) - Num(rows[^1]?["height"]);
        rows.RemoveAt(rows.Count - 1);
    }

    private static void TableAddColumn(JsonObject t)
    {
        var columns = t["columns"]!.AsArray();
        var width = Num(columns[^1]);
        columns.Add(width);
        foreach (var row in t["rows"]!.AsArray().OfType<JsonObject>()) row["cells"]!.AsArray().Add(new JsonObject());
        t["w"] = Num(t["w"]) + width;
    }

    private static void TableRemoveColumn(JsonObject t)
    {
        var columns = t["columns"]!.AsArray();
        t["w"] = Num(t["w"]) - Num(columns[^1]);
        columns.RemoveAt(columns.Count - 1);
        foreach (var row in t["rows"]!.AsArray().OfType<JsonObject>()) row["cells"]!.AsArray().RemoveAt(row["cells"]!.AsArray().Count - 1);
    }

    private void BuildChartSection(JsonObject el)
    {
        var type = (string?)el["chartType"] ?? "column";
        var pie = type is "pie" or "doughnut";
        var series = el["series"]!.AsArray().OfType<JsonObject>().ToList();
        var categories = el["categories"]!.AsArray();
        var shown = pie ? series.Take(1).ToList() : series;
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition(1.2, GridUnitType.Star));
        foreach (var _ in shown) grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (var r = 0; r <= categories.Count; r++) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var i = 0; i < shown.Count; i++)
        {
            var index = i;
            var name = CellInput((string?)shown[i]["name"] ?? "", v => EditElement(c => c["series"]![index]!["name"] = v, $"chart.series:{index}"));
            Grid.SetColumn(name, i + 1); grid.Children.Add(name);
        }
        for (var r = 0; r < categories.Count; r++)
        {
            var row = r;
            var label = CellInput(categories[r]?.ToString() ?? "", v => EditElement(c => c["categories"]![row] = v, $"chart.category:{row}"));
            Grid.SetRow(label, r + 1); grid.Children.Add(label);
            for (var i = 0; i < shown.Count; i++)
            {
                var index = i;
                var value = shown[i]["values"]?[r];
                var input = CellInput(value is null ? "" : Num(value).ToString("0.##########", CultureInfo.InvariantCulture), v =>
                {
                    if (v.Length > 0 && !double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return;
                    EditElement(c => c["series"]![index]!["values"]![row] = v.Length == 0 ? null : double.Parse(v, CultureInfo.InvariantCulture), $"chart.value:{index}:{row}");
                });
                Grid.SetRow(input, r + 1); Grid.SetColumn(input, i + 1); grid.Children.Add(input);
            }
        }
        var toggles = new List<Control> { Toggle("数据标签", null, (bool?)el["dataLabels"] ?? false, on => EditElement(c => c["dataLabels"] = on)) };
        if (!pie) toggles.Add(Toggle("堆积", null, (bool?)el["stacked"] ?? false, on => EditElement(c => c["stacked"] = on)));
        var rowTools = new List<Control>
        {
            Tool("加一行", () => EditElement(c =>
            {
                var cats = c["categories"]!.AsArray();
                cats.Add($"分类 {cats.Count + 1}");
                foreach (var s in c["series"]!.AsArray().OfType<JsonObject>()) s["values"]!.AsArray().Add(0);
            })),
            Tool("删一行", () => EditElement(c =>
            {
                var cats = c["categories"]!.AsArray();
                if (cats.Count <= 1) return;
                cats.RemoveAt(cats.Count - 1);
                foreach (var s in c["series"]!.AsArray().OfType<JsonObject>()) s["values"]!.AsArray().RemoveAt(s["values"]!.AsArray().Count - 1);
            })),
        };
        if (!pie)
        {
            rowTools.Add(Tool("加一列", () => EditElement(c =>
            {
                var all = c["series"]!.AsArray();
                if (all.Count >= 20) return;
                all.Add(new JsonObject { ["name"] = $"系列 {all.Count + 1}", ["values"] = new JsonArray(c["categories"]!.AsArray().Select(_ => (JsonNode?)0).ToArray()) });
            })));
            rowTools.Add(Tool("删一列", () => EditElement(c => { var all = c["series"]!.AsArray(); if (all.Count > 1) all.RemoveAt(all.Count - 1); })));
        }
        var legend = (string?)el["legend"] ?? (pie || series.Count > 1 ? "bottom" : "none");
        _panel.Children.Add(Section("图表",
            Grid2(
                Wide(FieldBox("类型", Select(type, ChartTypes, v => EditElement(c => c["chartType"] = v)))),
                FieldBox("图例", Select(legend, [("none", "不显示"), ("top", "上"), ("bottom", "下"), ("left", "左"), ("right", "右")], v => EditElement(c => c["legend"] = v))),
                FieldBox("数字格式", Select((string?)el["numberFormat"] ?? "General",
                    [("General", "常规"), ("0", "整数"), ("0.0", "一位小数"), ("#,##0", "千分位"), ("0%", "百分比"), ("0.0%", "百分比一位小数")],
                    v => EditElement(c => { if (v == "General") c.Remove("numberFormat"); else c["numberFormat"] = v; })))),
            Tools(toggles.ToArray()),
            grid,
            Tools(rowTools.ToArray())));
    }

    private TextBox CellInput(string value, Action<string> set)
    {
        var box = new TextBox { Classes = { "se-input" }, Text = value, FontSize = 12, Height = 28, MinHeight = 28, Padding = new Thickness(6, 0) };
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty && !_building && (box.Text ?? "") != value) { value = box.Text ?? ""; set(value); }
        };
        return box;
    }

    // ------------------------------------------------------------------ edit helpers

    /// <summary>
    /// Set while a field that keeps focus (number, colour, text) reports a change: consecutive
    /// changes to that field merge into one undo step and the panel is not rebuilt under the cursor.
    /// </summary>
    private string? _fieldKey;

    private void FromField(string key, Action change)
    {
        _fieldKey = key;
        try { change(); }
        finally { _fieldKey = null; }
    }

    private void Edit(Action edit, string? key = null)
    {
        key ??= _fieldKey;
        Change(edit, key, refresh: key == null);
    }

    private void EditElement(Action<JsonObject> edit, string? key = null)
    {
        if (Selected is not { } el) return;
        key ??= _fieldKey;
        Change(() => edit(el), key, refresh: false);
        if (key == null) BuildProperties();
    }

    private void EditText(Action<JsonObject> edit) => EditElement(el => { if (el["text"] is JsonObject body) edit(body); });

    /// <summary>Sets a style on the whole text: on body.style, removing the same key from paragraphs and runs.</summary>
    private static void SetTextStyle(JsonObject body, string key, JsonNode? value)
    {
        var style = body["style"] as JsonObject ?? (JsonObject)(body["style"] = new JsonObject());
        style[key] = value;
        foreach (var p in body["paragraphs"]!.AsArray().OfType<JsonObject>())
        {
            (p["style"] as JsonObject)?.Remove(key);
            foreach (var r in p["runs"]!.AsArray().OfType<JsonObject>()) r.Remove(key);
        }
    }

    private static string ParagraphText(JsonObject paragraph) =>
        string.Concat(paragraph["runs"]?.AsArray().OfType<JsonObject>().Select(r => (string?)r["text"] ?? "") ?? []);

    private static void SetParagraphs(JsonObject body, Action<JsonObject> edit)
    {
        foreach (var p in body["paragraphs"]!.AsArray().OfType<JsonObject>()) edit(p);
    }

    // ------------------------------------------------------------------ controls

    private static StackPanel Section(string title, params Control[] children)
    {
        var section = new StackPanel { Classes = { "se-sec" } };
        section.Children.Add(new TextBlock { Text = title, Classes = { "se-sectitle" } });
        section.Children.AddRange(children);
        return section;
    }

    private sealed class WideField(Control content) : ContentControl
    {
        public Control Field { get; } = content;
    }

    private static Control Wide(Control field) => new WideField(field);

    /// <summary>Two columns; wide fields take a whole row.</summary>
    private static Control Grid2(params Control[] fields)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10, RowSpacing = 10 };
        int row = -1, column = 2;
        foreach (var item in fields)
        {
            var wide = item is WideField;
            var field = item is WideField w ? w.Field : item;
            if (wide || column == 2) { row++; column = 0; grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto)); }
            Grid.SetRow(field, row); Grid.SetColumn(field, column);
            if (wide) { Grid.SetColumnSpan(field, 2); column = 2; } else column++;
            grid.Children.Add(field);
        }
        return grid;
    }

    private static Control FieldBox(string label, Control control) =>
        new StackPanel { Children = { new TextBlock { Text = label, Classes = { "se-label" } }, control } };

    private static TextBlock Note(string text) => new() { Text = text, Classes = { "se-note" } };

    private static WrapPanel Tools(params Control[] children)
    {
        var panel = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        panel.Children.AddRange(children);
        return panel;
    }

    private Button Tool(string label, Action action)
    {
        var button = new Button { Classes = { "se-tool" }, Content = label };
        button.Click += (_, _) => action();
        return button;
    }

    private ToggleButton Toggle(string label, string? tip, bool pressed, Action<bool> set,
        FontWeight? weight = null, FontStyle? style = null, TextDecorationCollection? decorations = null)
    {
        var text = new TextBlock { Text = label, TextDecorations = decorations };
        if (weight is { } w) text.FontWeight = w;
        if (style is { } s) text.FontStyle = s;
        var button = new ToggleButton { Classes = { "se-tool" }, Content = text, IsChecked = pressed };
        if (tip != null) { ToolTip.SetTip(button, tip); Avalonia.Automation.AutomationProperties.SetName(button, tip); }
        // The pressed state follows the element; a style applied to selected characters only leaves it as it was.
        button.Click += (_, _) => { button.IsChecked = pressed; set(!pressed); };
        return button;
    }

    private TextBox Number(double value, Action<double> set, string key)
    {
        var text = Math.Round(value, 2).ToString("0.##", CultureInfo.InvariantCulture);
        var box = new TextBox { Classes = { "se-input" }, Text = text };
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty || _building || box.Text == text) return;
            if (!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n) || Math.Abs(n) > 100000) return;
            text = box.Text!;
            FromField(key, () => set(n));
        };
        box.LostFocus += (_, _) =>
        {
            _mergeKey = null;
            if (box.Text != text) box.Text = text;
        };
        return box;
    }

    private ComboBox Select(string? value, (string Value, string Label)[] options, Action<string> set)
    {
        var box = new ComboBox
        {
            Classes = { "se-input" },
            ItemsSource = options.Select(o => o.Label).ToArray(),
            SelectedIndex = Array.FindIndex(options, o => o.Value == value),
        };
        box.SelectionChanged += (_, _) =>
        {
            if (!_building && box.SelectedIndex is var i && i >= 0 && options[i].Value != value) { value = options[i].Value; set(value); }
        };
        return box;
    }

    private Button ColorButton(string? value, Action<string> set, string key = "color")
    {
        var current = IsHexColor(value) ? value!.ToUpperInvariant() : "#000000";
        var chip = new Border { Classes = { "se-chip" }, Background = Brush(current) };
        var hex = new TextBlock { Text = current, VerticalAlignment = VerticalAlignment.Center };
        var button = new Button { Classes = { "se-color" }, Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { chip, hex } } };
        Avalonia.Automation.AutomationProperties.SetName(button, "颜色 " + current);
        void Apply(string color)
        {
            color = color.ToUpperInvariant();
            if (color == current) return;
            current = color; chip.Background = Brush(color); hex.Text = color;
            FromField(key, () => set(color));
        }
        button.Click += (_, _) =>
        {
            // Use the property panel's left edge so a narrow field never anchors the palette over the canvas.
            var offset = button.TranslatePoint(default, _panel)?.X ?? 0;
            var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft, HorizontalOffset = -offset };
            flyout.FlyoutPresenterClasses.Add("se-flyout");
            flyout.Content = ColorPopup(() => current, Apply, flyout);
            flyout.ShowAt(button);
        };
        return button;
    }

    /// <summary>The web editor's colour popover: deck colours, common colours, hex input and the system colour dialog.</summary>
    private Control ColorPopup(Func<string> current, Action<string> apply, Flyout flyout)
    {
        var swatches = new List<(Button Button, string Color)>();
        var hex = new TextBox { Classes = { "se-hexinput" }, Text = current()[1..], MaxLength = 7 };
        void Mark()
        {
            foreach (var (b, c) in swatches) b.Classes.Set("selected", c == current());
        }
        void Pick(string color)
        {
            apply(color);
            hex.Text = current()[1..];
            Mark();
        }
        WrapPanel Swatches(IEnumerable<string> colors)
        {
            var panel = new WrapPanel { Width = 208 };
            foreach (var color in colors)
            {
                var swatch = new Button { Classes = { "se-swatch" }, Content = new Border { Classes = { "se-swatchchip" }, Background = Brush(color) } };
                ToolTip.SetTip(swatch, color);
                swatch.Click += (_, _) => Pick(color);
                swatches.Add((swatch, color));
                panel.Children.Add(swatch);
            }
            return panel;
        }
        hex.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            var value = (hex.Text ?? "").Trim().TrimStart('#');
            if (value.Length == 6 && value.All(char.IsAsciiHexDigit)) { apply("#" + value); Mark(); }
        };
        var custom = new Button
        {
            Classes = { "se-custom" },
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children =
                {
                    new Ellipse
                    {
                        Width = 16, Height = 16,
                        Fill = new ConicGradientBrush
                        {
                            GradientStops =
                            {
                                new GradientStop(Color.Parse("#F44336"), 0), new GradientStop(Color.Parse("#FFEB3B"), 0.17),
                                new GradientStop(Color.Parse("#4CAF50"), 0.33), new GradientStop(Color.Parse("#00BCD4"), 0.5),
                                new GradientStop(Color.Parse("#3F51B5"), 0.67), new GradientStop(Color.Parse("#E91E63"), 0.83),
                                new GradientStop(Color.Parse("#F44336"), 1),
                            },
                        },
                    },
                    new TextBlock { Text = "自定义", VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        ToolTip.SetTip(custom, "自定义");
        custom.Click += (_, _) =>
        {
            flyout.Hide();
            if (SystemColorDialog.Pick(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero, current()) is { } chosen) apply(chosen);
        };
        var hexBox = new Border
        {
            Classes = { "se-hex" },
            Child = new DockPanel { Children = { new TextBlock { Text = "#", Classes = { "se-note" }, VerticalAlignment = VerticalAlignment.Center }, hex } },
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        row.Children.Add(hexBox);
        Grid.SetColumn(custom, 1); row.Children.Add(custom);
        var content = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "文稿颜色", Classes = { "se-poplabel" } }, Swatches(DeckColors()),
                new TextBlock { Text = "常用颜色", Classes = { "se-poplabel" }, Margin = new Thickness(0, 12, 0, 8) }, Swatches(CommonColors),
                row,
            },
        };
        Mark();
        return new Border { Classes = { "se-pop" }, Width = 232, Child = content };
    }

    /// <summary>Theme text and background colours first, then the deck's colours by frequency.</summary>
    private List<string> DeckColors()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        void Add(JsonNode? color)
        {
            if ((string?)color is { } c && IsHexColor(c)) counts[c.ToUpperInvariant()] = counts.GetValueOrDefault(c.ToUpperInvariant()) + 1;
        }
        void Visit(JsonNode? node)
        {
            if (node is JsonArray array) { foreach (var child in array) Visit(child); return; }
            if (node is not JsonObject obj) return;
            foreach (var (key, value) in obj)
            {
                if (key == "color" && value is JsonValue) Add(value);
                else Visit(value);
            }
        }
        Visit(_doc.Deck["slides"]);
        var theme = _doc.Deck["theme"];
        IEnumerable<string?> palette = (theme?["palette"] as JsonArray)?.Select(c => (string?)c) ?? [];
        var first = new[] { (string?)theme?["textColor"], (string?)theme?["background"] }.Concat(palette).OfType<string>()
            .Where(IsHexColor).Select(c => c.ToUpperInvariant()).Distinct().ToList();
        return first.Concat(counts.OrderByDescending(p => p.Value).Select(p => p.Key).Where(c => !first.Contains(c))).Take(16).ToList();
    }

    private static IBrush Brush(string color) => Color.TryParse(color, out var c) ? new SolidColorBrush(c) : Brushes.Transparent;
    private static bool IsHexColor(string? value) => value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(char.IsAsciiHexDigit);
}

/// <summary>The Windows colour dialog, for colours outside the palettes (the web editor's「自定义」).</summary>
internal static class SystemColorDialog
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ChooseColorInfo
    {
        public int Size;
        public IntPtr Owner, Instance;
        public int Result;
        public IntPtr CustomColors;
        public int Flags;
        public IntPtr Data, Hook, Template;
    }

    [System.Runtime.InteropServices.DllImport("comdlg32.dll", EntryPoint = "ChooseColorW")]
    private static extern bool ChooseColor(ref ChooseColorInfo info);

    // Colours the user adds to the dialog's custom slots, kept for the session.
    private static readonly IntPtr Custom = Zeroed(16 * 4);

    private static IntPtr Zeroed(int bytes)
    {
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(bytes);
        for (var i = 0; i < bytes; i += 4) System.Runtime.InteropServices.Marshal.WriteInt32(buffer, i, 0xFFFFFF);
        return buffer;
    }

    public static string? Pick(IntPtr owner, string initial)
    {
        var color = Color.TryParse(initial, out var parsed) ? parsed : Colors.Black;
        var info = new ChooseColorInfo
        {
            Size = System.Runtime.InteropServices.Marshal.SizeOf<ChooseColorInfo>(),
            Owner = owner,
            Result = color.R | color.G << 8 | color.B << 16,
            CustomColors = Custom,
            Flags = 0x1 | 0x2, // CC_RGBINIT | CC_FULLOPEN
        };
        if (!ChooseColor(ref info)) return null;
        return $"#{info.Result & 0xFF:X2}{(info.Result >> 8) & 0xFF:X2}{(info.Result >> 16) & 0xFF:X2}";
    }
}
