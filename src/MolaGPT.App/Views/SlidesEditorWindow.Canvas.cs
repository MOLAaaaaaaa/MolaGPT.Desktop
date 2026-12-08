using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Views;

internal sealed partial class SlidesEditorWindow
{
    private enum DragKind { Move, Resize, LineEnd, Marquee }

    private sealed class DragState
    {
        public DragKind Kind;
        public Point Start, Current;
        public string? Handle;
        public Rect Group;
        public readonly Dictionary<string, JsonObject> Originals = new(StringComparer.Ordinal);
        public bool Moved, Layered;
        public double Dx, Dy;
        public Rect Target;
    }

    private sealed record TextEdit(string PageId, string Id);

    private static readonly string[] HandleNames = ["nw", "n", "ne", "e", "se", "s", "sw", "w"];
    private readonly List<string> _selection = [];
    private readonly List<double> _guideX = [], _guideY = [];
    private DragState? _drag;
    private TextEdit? _textEdit;
    private Task? _textCommit;
    private Bitmap? _layerBase, _layerTop;
    private int _layerTicket;

    private JsonObject? Find(string id) => Elements.OfType<JsonObject>().FirstOrDefault(e => LocalSlideDraft.Id(e) == id);
    private JsonObject? Selected => _selection.Count == 1 && _doc.Loaded ? Find(_selection[0]) : null;
    private List<JsonObject> SelectedElements => _selection.Select(Find).OfType<JsonObject>().ToList();
    private double Scale => _paper.TransformToVisual(_stageHost) is { } m && m.M11 > 0 ? m.M11 : 1;
    private IBrush Brand => this.FindResource("Brush.Primary") as IBrush ?? Brushes.IndianRed;

    private void AttachCanvas()
    {
        _paper.PointerPressed += OnPaperPressed;
        _paper.PointerMoved += OnPaperMoved;
        _paper.PointerReleased += OnPaperReleased;
        _paper.PointerCaptureLost += (_, _) => { if (_drag != null) EndDrag(false); };
        DragDrop.SetAllowDrop(_paper, true);
        _paper.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            e.DragEffects = Editable && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        });
        _paper.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            e.Handled = true;
            var point = e.GetPosition(_paper);
            if (Editable && e.DataTransfer.TryGetFiles()?.FirstOrDefault()?.TryGetLocalPath() is { } path)
                await Guard(() => InsertFile(path, point));
        });
    }

    private void SelectionChanged()
    {
        _mergeKey = null;
        if (_aiRun == null) _activity = null;
        BuildProperties();
        PaintOverlay();
    }

    private void OnPaperPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_doc.Loaded || !e.GetCurrentPoint(_paper).Properties.IsLeftButtonPressed) return;
        CommitTextEdit();
        _paper.Focus();
        var p = e.GetPosition(_paper);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (Editable && HandleAt(p) is { } handle && Selected is { } target)
        {
            _drag = new DragState { Kind = handle is "p1" or "p2" ? DragKind.LineEnd : DragKind.Resize, Handle = handle, Start = p, Current = p, Group = Box(target) };
            _drag.Originals[LocalSlideDraft.Id(target)] = (JsonObject)target.DeepClone();
            e.Pointer.Capture(_paper);
            e.Handled = true;
            return;
        }
        var hit = HitTest(p);
        if (hit == null)
        {
            if (!shift && _selection.Count > 0) { _selection.Clear(); SelectionChanged(); }
            _drag = new DragState { Kind = DragKind.Marquee, Start = p, Current = p };
            e.Pointer.Capture(_paper);
            return;
        }
        var id = LocalSlideDraft.Id(hit);
        if (e.ClickCount == 2 && Editable && (string?)hit["type"] is "text" or "shape")
        {
            _selection.Clear(); _selection.Add(id); SelectionChanged();
            _ = Guard(() => BeginTextEditAsync(hit));
            e.Handled = true;
            return;
        }
        if (shift)
        {
            if (!_selection.Remove(id)) _selection.Add(id);
            SelectionChanged();
            return;
        }
        if (!_selection.Contains(id)) { _selection.Clear(); _selection.Add(id); SelectionChanged(); }
        if (!Editable) return;
        var moving = SelectedElements;
        _drag = new DragState { Kind = DragKind.Move, Start = p, Current = p, Group = Union(moving.Select(Box)) };
        foreach (var el in moving) _drag.Originals[LocalSlideDraft.Id(el)] = (JsonObject)el.DeepClone();
        e.Pointer.Capture(_paper);
        e.Handled = true;
    }

    private void OnPaperMoved(object? sender, PointerEventArgs e)
    {
        if (_drag is not { } d) return;
        var p = e.GetPosition(_paper);
        var dx = p.X - d.Start.X; var dy = p.Y - d.Start.Y;
        if (!d.Moved && Math.Abs(dx) < 3 / Scale && Math.Abs(dy) < 3 / Scale) return;
        d.Moved = true;
        d.Current = p;
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        switch (d.Kind)
        {
            case DragKind.Move:
                (d.Dx, d.Dy) = Snap(d.Group, dx, dy, d.Originals.Keys, alt);
                d.Target = d.Group.Translate(new Vector(d.Dx, d.Dy));
                break;
            case DragKind.Resize:
            {
                var original = d.Originals.Values.First();
                var keep = ((string?)original["type"] == "image") != e.KeyModifiers.HasFlag(KeyModifiers.Shift) && d.Handle!.Length == 2;
                d.Target = ResizeBox(d.Group, d.Handle!, dx, dy, keep);
                break;
            }
            case DragKind.LineEnd:
                (d.Dx, d.Dy) = (dx, dy);
                break;
        }
        if (d.Kind is DragKind.Move or DragKind.Resize && !d.Layered) { d.Layered = true; _ = Guard(() => ShowLayersAsync(d)); }
        ApplyLayerTransform();
        PaintOverlay();
    }

    private void OnPaperReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_drag == null) return;
        EndDrag(true);
        e.Pointer.Capture(null);
    }

    private void EndDrag(bool commit)
    {
        if (_drag is not { } d) return;
        _drag = null;
        _guideX.Clear(); _guideY.Clear();
        var changed = false;
        if (commit && d.Moved)
        {
            switch (d.Kind)
            {
                case DragKind.Marquee:
                {
                    var area = new Rect(d.Start, d.Current).Normalize();
                    foreach (var el in Elements.OfType<JsonObject>())
                        if (area.Intersects(Box(el)) && !_selection.Contains(LocalSlideDraft.Id(el))) _selection.Add(LocalSlideDraft.Id(el));
                    SelectionChanged();
                    break;
                }
                case DragKind.Move when d.Dx != 0 || d.Dy != 0:
                    changed = true;
                    Change(() =>
                    {
                        foreach (var (id, original) in d.Originals)
                            if (Find(id) is { } el) SetBox(el, Box(original).Translate(new Vector(d.Dx, d.Dy)));
                    }, refresh: false);
                    break;
                case DragKind.Resize when d.Target != d.Group:
                    changed = true;
                    Change(() => { if (Find(d.Originals.Keys.First()) is { } el) SetBox(el, d.Target); }, refresh: false);
                    break;
                case DragKind.LineEnd:
                    changed = true;
                    Change(() =>
                    {
                        if (Find(d.Originals.Keys.First()) is not { } el) return;
                        var original = d.Originals.Values.First();
                        var end = d.Handle == "p1" ? "1" : "2";
                        el["x" + end] = Math.Round(Num(original["x" + end]) + d.Dx, 2);
                        el["y" + end] = Math.Round(Num(original["y" + end]) + d.Dy, 2);
                    }, refresh: false);
                    break;
            }
        }
        // The moved layer stays on screen until the next full render replaces it.
        if (!changed) HideLayer();
        BuildProperties();
        PaintOverlay();
    }

    private JsonObject? HitTest(Point p)
    {
        var tolerance = 5 / Scale;
        foreach (var el in Elements.OfType<JsonObject>().Reverse())
        {
            if ((string?)el["type"] == "line")
            {
                if (DistanceToSegment(p, new Point(Num(el["x1"]), Num(el["y1"])), new Point(Num(el["x2"]), Num(el["y2"]))) <= tolerance + 2) return el;
                continue;
            }
            var box = Box(el);
            var local = Unrotate(p, box, Num(el["rotation"]));
            if (box.Inflate(tolerance / 2).Contains(local)) return el;
        }
        return null;
    }

    private string? HandleAt(Point p)
    {
        if (Selected is not { } el || _textEdit != null) return null;
        var reach = 7 / Scale;
        if ((string?)el["type"] == "line")
        {
            if (Distance(p, new Point(Num(el["x1"]), Num(el["y1"]))) <= reach) return "p1";
            if (Distance(p, new Point(Num(el["x2"]), Num(el["y2"]))) <= reach) return "p2";
            return null;
        }
        var box = Box(el);
        var local = Unrotate(p, box, Num(el["rotation"]));
        foreach (var name in HandleNames)
            if (Distance(local, HandlePoint(box, name)) <= reach) return name;
        return null;
    }

    private static Point HandlePoint(Rect box, string name) => new(
        name.Contains('w') ? box.Left : name.Contains('e') ? box.Right : box.Center.X,
        name.Contains('n') ? box.Top : name.Contains('s') ? box.Bottom : box.Center.Y);

    private static Point Unrotate(Point p, Rect box, double degrees)
    {
        if (degrees == 0) return p;
        var a = -degrees * Math.PI / 180;
        var c = box.Center; var x = p.X - c.X; var y = p.Y - c.Y;
        return new Point(c.X + x * Math.Cos(a) - y * Math.Sin(a), c.Y + x * Math.Sin(a) + y * Math.Cos(a));
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double DistanceToSegment(Point p, Point a, Point b)
    {
        var dx = b.X - a.X; var dy = b.Y - a.Y;
        var length = dx * dx + dy * dy;
        var t = length == 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length, 0, 1);
        return Distance(p, new Point(a.X + t * dx, a.Y + t * dy));
    }

    private static Rect Union(IEnumerable<Rect> boxes) => boxes.Aggregate((a, b) => a.Union(b));

    /// <summary>Snaps to page edges and centre lines and to other elements' edges and centres; Alt turns it off.</summary>
    private (double Dx, double Dy) Snap(Rect box, double dx, double dy, IEnumerable<string> moving, bool off)
    {
        _guideX.Clear(); _guideY.Clear();
        if (off) return (dx, dy);
        var skip = moving.ToHashSet();
        var xs = new List<double> { 0, _paper.Width / 2, _paper.Width };
        var ys = new List<double> { 0, _paper.Height / 2, _paper.Height };
        foreach (var el in Elements.OfType<JsonObject>())
        {
            if (skip.Contains(LocalSlideDraft.Id(el))) continue;
            var b = Box(el);
            xs.AddRange([b.Left, b.Center.X, b.Right]);
            ys.AddRange([b.Top, b.Center.Y, b.Bottom]);
        }
        var threshold = 6 / Scale;
        (double Delta, double At)? Pick(double[] edges, List<double> targets)
        {
            (double Delta, double At)? best = null;
            foreach (var edge in edges)
                foreach (var target in targets)
                {
                    var delta = target - edge;
                    if (Math.Abs(delta) <= threshold && (best == null || Math.Abs(delta) < Math.Abs(best.Value.Delta))) best = (delta, target);
                }
            return best;
        }
        if (Pick([box.Left + dx, box.Center.X + dx, box.Right + dx], xs) is { } sx) { dx += sx.Delta; _guideX.Add(sx.At); }
        if (Pick([box.Top + dy, box.Center.Y + dy, box.Bottom + dy], ys) is { } sy) { dy += sy.Delta; _guideY.Add(sy.At); }
        return (dx, dy);
    }

    private static Rect ResizeBox(Rect from, string handle, double dx, double dy, bool keepRatio)
    {
        double x = from.X, y = from.Y, w = from.Width, h = from.Height;
        if (handle.Contains('w')) { x += dx; w -= dx; }
        if (handle.Contains('e')) w += dx;
        if (handle.Contains('n')) { y += dy; h -= dy; }
        if (handle.Contains('s')) h += dy;
        if (keepRatio && from.Width > 0 && from.Height > 0)
        {
            var ratio = from.Width / from.Height;
            if (Math.Abs(w - from.Width) / from.Width > Math.Abs(h - from.Height) / from.Height)
            {
                var nh = w / ratio;
                if (handle.Contains('n')) y += h - nh;
                h = nh;
            }
            else
            {
                var nw = h * ratio;
                if (handle.Contains('w')) x += w - nw;
                w = nw;
            }
        }
        if (w < 4) { if (handle.Contains('w')) x -= 4 - w; w = 4; }
        if (h < 4) { if (handle.Contains('n')) y -= 4 - h; h = 4; }
        return new Rect(Math.Round(x, 2), Math.Round(y, 2), Math.Round(w, 2), Math.Round(h, 2));
    }

    /// <summary>
    /// While dragging, the page is shown without the moving elements and the elements as a
    /// separate transparent layer, so they follow the pointer without re-rendering every frame.
    /// </summary>
    private async Task ShowLayersAsync(DragState d)
    {
        var ticket = ++_layerTicket;
        var ids = d.Originals.Keys.ToHashSet();
        var below = (JsonObject)Page.DeepClone();
        var above = (JsonObject)Page.DeepClone();
        var belowElements = below["elements"]!.AsArray();
        for (var i = belowElements.Count - 1; i >= 0; i--)
            if (ids.Contains(LocalSlideDraft.Id(belowElements[i]))) belowElements.RemoveAt(i);
        var aboveElements = above["elements"]!.AsArray();
        for (var i = aboveElements.Count - 1; i >= 0; i--)
            if (!ids.Contains(LocalSlideDraft.Id(aboveElements[i]))) aboveElements.RemoveAt(i);
        above["background"] = new JsonObject { ["type"] = "solid", ["color"] = "#FFFFFF", ["alpha"] = 0 };
        var baseTask = RenderSlideAsync(below, 1600, false, _life.Token);
        var topTask = RenderSlideAsync(above, 1600, true, _life.Token);
        var baseBitmap = await baseTask;
        var topBitmap = await topTask;
        if (_closed || ticket != _layerTicket || _drag != d)
        {
            baseBitmap.Dispose(); topBitmap.Dispose();
            return;
        }
        var (oldBase, oldTop) = (_layerBase, _layerTop);
        _layerBase = baseBitmap; _layerTop = topBitmap;
        _image.Source = baseBitmap;
        _layer.Source = topBitmap;
        _layer.IsVisible = true;
        ApplyLayerTransform();
        oldBase?.Dispose(); oldTop?.Dispose();
    }

    private void ApplyLayerTransform()
    {
        if (_drag is not { } d || !_layer.IsVisible) return;
        _layer.RenderTransform = d.Kind == DragKind.Resize && d.Group.Width > 0 && d.Group.Height > 0
            ? new MatrixTransform(new Matrix(
                d.Target.Width / d.Group.Width, 0, 0, d.Target.Height / d.Group.Height,
                d.Target.X - d.Group.X * d.Target.Width / d.Group.Width,
                d.Target.Y - d.Group.Y * d.Target.Height / d.Group.Height))
            : new TranslateTransform(d.Dx, d.Dy);
    }

    private void HideLayer()
    {
        _layerTicket++;
        _layer.IsVisible = false;
        _layer.Source = null;
        _layer.RenderTransform = null;
        if (_layerBase != null && ReferenceEquals(_image.Source, _layerBase)) _image.Source = _bitmap;
        _layerBase?.Dispose(); _layerTop?.Dispose();
        _layerBase = _layerTop = null;
    }

    /// <summary>Selection frames, handles, snap guides and the marquee, sized to stay constant on screen.</summary>
    private void PaintOverlay()
    {
        _overlay.Children.Clear();
        if (!_doc.Loaded) return;
        var s = Scale;
        var stroke = 1.5 / s;
        var brand = Brand;
        var d = _drag;
        foreach (var el in SelectedElements)
        {
            if ((string?)el["type"] == "line")
            {
                var a = new Point(Num(el["x1"]), Num(el["y1"]));
                var b = new Point(Num(el["x2"]), Num(el["y2"]));
                if (d is { Kind: DragKind.Move }) { a += new Vector(d.Dx, d.Dy); b += new Vector(d.Dx, d.Dy); }
                if (d is { Kind: DragKind.LineEnd }) { if (d.Handle == "p1") a += new Vector(d.Dx, d.Dy); else b += new Vector(d.Dx, d.Dy); }
                _overlay.Children.Add(new Line { StartPoint = a, EndPoint = b, Stroke = brand, StrokeThickness = stroke });
                if (_selection.Count == 1 && Editable) { AddHandle(a, s); AddHandle(b, s); }
                continue;
            }
            var box = Box(el);
            if (d is { Kind: DragKind.Move, Moved: true }) box = box.Translate(new Vector(d.Dx, d.Dy));
            if (d is { Kind: DragKind.Resize, Moved: true }) box = d.Target;
            var rotation = Num(el["rotation"]);
            var frame = new Border
            {
                Width = box.Width, Height = box.Height, BorderBrush = brand, BorderThickness = new Thickness(stroke),
                RenderTransform = rotation == 0 ? null : new RotateTransform(rotation),
            };
            Canvas.SetLeft(frame, box.X); Canvas.SetTop(frame, box.Y);
            _overlay.Children.Add(frame);
            if (_selection.Count == 1 && Editable && _textEdit == null)
                foreach (var name in HandleNames)
                    AddHandle(Rotate(HandlePoint(box, name), box, rotation), s);
        }
        foreach (var x in _guideX) _overlay.Children.Add(new Line { StartPoint = new Point(x, 0), EndPoint = new Point(x, _paper.Height), Stroke = brand, StrokeThickness = 1 / s, StrokeDashArray = [4, 3] });
        foreach (var y in _guideY) _overlay.Children.Add(new Line { StartPoint = new Point(0, y), EndPoint = new Point(_paper.Width, y), Stroke = brand, StrokeThickness = 1 / s, StrokeDashArray = [4, 3] });
        if (d is { Kind: DragKind.Marquee, Moved: true })
        {
            var area = new Rect(d.Start, d.Current).Normalize();
            var marquee = new Border
            {
                Width = area.Width, Height = area.Height, BorderBrush = brand, BorderThickness = new Thickness(1 / s),
                Background = this.FindResource("Brush.Primary.Tint") as IBrush,
            };
            Canvas.SetLeft(marquee, area.X); Canvas.SetTop(marquee, area.Y);
            _overlay.Children.Add(marquee);
        }
    }

    private void AddHandle(Point at, double scale)
    {
        var size = 8 / scale;
        var handle = new Border { Classes = { "se-handle" }, Width = size, Height = size, BorderThickness = new Thickness(1.25 / scale), CornerRadius = new CornerRadius(2 / scale) };
        Canvas.SetLeft(handle, at.X - size / 2); Canvas.SetTop(handle, at.Y - size / 2);
        _overlay.Children.Add(handle);
    }

    private static Point Rotate(Point p, Rect box, double degrees) => degrees == 0 ? p : Unrotate(p, box, -degrees);

    // ------------------------------------------------------------------ text on the canvas

    /// <summary>Opens the element's text in the web editor's text editing, laid over the page.</summary>
    private async Task BeginTextEditAsync(JsonObject el)
    {
        await CommitTextEditAsync();
        if (!Editable || !ReferenceEquals(Find(LocalSlideDraft.Id(el)), el)) return;
        var edit = new TextEdit(LocalSlideDraft.Id(Page), LocalSlideDraft.Id(el));
        _textEdit = edit; _textCommit = null;
        PaintOverlay();
        try
        {
            var layout = SlidesCore.Layout(_doc.Deck);
            var page = Page.ToJsonString();
            var svg = await Task.Run(() => _service.Core.Svg(layout, page), _life.Token);
            await _renderer.EnsureFontsAsync(svg, _life.Token);
            var background = SlidesCore.NeedsExtendedLayout(layout, page)
                ? await Task.Run(() => _service.Core.Svg(layout, page, edit.Id), _life.Token) : null;
            if (_textEdit != edit) return;
            await LoadSlideImagesAsync(_doc.Deck, Page, _doc.Revision, _life.Token);
            if (_textEdit != edit) return;
            var origin = _paper.TranslatePoint(new Point(0, 0), _stageHost) ?? default;
            var scale = Scale;
            await _textEditor.StartAsync(_doc.Deck, Page, edit.Id,
                new Rect(origin, new Size(_paper.Width * scale, _paper.Height * scale)), scale, _life.Token, background);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailure("text_edit_start", ex);
            if (_textEdit != edit) return;
            _textEdit = null;
            _textEditor.Reset();
            PaintOverlay();
            ShowProblem("无法编辑文字：" + ex.Message);
        }
    }

    private void CommitTextEdit() => _ = Guard(CommitTextEditAsync);

    private Task CommitTextEditAsync() => _textEdit is { } edit ? _textCommit ??= FinishTextEditAsync(edit) : Task.CompletedTask;

    /// <summary>Takes the edited paragraphs; styles the panel set on the whole text meanwhile stay.</summary>
    private async Task FinishTextEditAsync(TextEdit edit)
    {
        JsonObject? text;
        try { text = await _textEditor.FinishAsync().WaitAsync(TimeSpan.FromSeconds(3), _life.Token); }
        catch (Exception ex) when (ex is TimeoutException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            _textEdit = null;
            _textEditor.Reset();
            PaintOverlay();
            throw new InvalidOperationException("文字编辑未响应，已保留提交前的内容。", ex);
        }
        if (_textEdit != edit) return;
        _textEdit = null;
        if (text?["paragraphs"] is JsonArray paragraphs && Editable
            && Pages.OfType<JsonObject>().FirstOrDefault(p => LocalSlideDraft.Id(p) == edit.PageId)?["elements"]?.AsArray()
                .OfType<JsonObject>().FirstOrDefault(e => LocalSlideDraft.Id(e) == edit.Id) is { } el)
        {
            Change(() =>
            {
                var body = el["text"] as JsonObject ?? new JsonObject { ["valign"] = "middle" };
                body["paragraphs"] = paragraphs.DeepClone();
                el["text"] = body;
            }, refresh: false);
            BuildProperties();
        }
        PaintOverlay();
        // The text page covers the page until the page image underneath shows the new text.
        WhenPainted(_textEditor.Hide);
    }

    /// <summary>While text is being edited, bold, italic, colour and size go to the selected characters first.</summary>
    private void StyleText(string key, JsonNode? value)
    {
        var field = _fieldKey;
        _ = Guard(async () =>
        {
            if (_textEdit != null && await _textEditor.ApplyToSelectionAsync(new JsonObject { [key] = value?.DeepClone() })) return;
            EditElement(el => { if (el["text"] is JsonObject body) SetTextStyle(body, key, value?.DeepClone()); }, field);
        });
    }
}
