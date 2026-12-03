using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using MolaGPT.App.Infrastructure;
using MolaGPT.Desktop.Services;
using SkiaSharp;

namespace MolaGPT.App.Views;

internal sealed partial class SlidesEditorWindow
{
    private List<JsonObject> _copied = [];
    private JsonObject[] _copiedAssets = [];

    private static string NewId(string prefix) => prefix + "_" + Guid.NewGuid().ToString("N")[..10];

    private static Rect Box(JsonObject el)
    {
        if ((string?)el["type"] == "line")
        {
            var x = Num(el["x1"]); var y = Num(el["y1"]); var x2 = Num(el["x2"]); var y2 = Num(el["y2"]);
            return new Rect(Math.Min(x, x2), Math.Min(y, y2), Math.Max(1, Math.Abs(x2 - x)), Math.Max(1, Math.Abs(y2 - y)));
        }
        return new Rect(Num(el["x"]), Num(el["y"]), Math.Max(1, Num(el["w"])), Math.Max(1, Num(el["h"])));
    }

    /// <summary>Moves and scales an element (and a group's children, a table's grid) into the target box.</summary>
    private static void SetBox(JsonObject el, Rect target)
    {
        var old = Box(el);
        double X(double x) => Math.Round(target.X + (x - old.X) * target.Width / old.Width, 2);
        double Y(double y) => Math.Round(target.Y + (y - old.Y) * target.Height / old.Height, 2);
        if ((string?)el["type"] == "line")
        {
            foreach (var key in new[] { "x1", "x2" }) el[key] = X(Num(el[key]));
            foreach (var key in new[] { "y1", "y2" }) el[key] = Y(Num(el[key]));
            return;
        }
        if (el["children"] is JsonArray children)
            foreach (var child in children.OfType<JsonObject>())
            {
                var b = Box(child);
                SetBox(child, new Rect(X(b.X), Y(b.Y), b.Width * target.Width / old.Width, b.Height * target.Height / old.Height));
            }
        if ((string?)el["type"] == "table")
        {
            if (el["columns"] is JsonArray columns)
                for (var i = 0; i < columns.Count; i++) columns[i] = Math.Max(1, Math.Round(Num(columns[i]) * target.Width / old.Width, 2));
            if (el["rows"] is JsonArray rows)
                foreach (var row in rows.OfType<JsonObject>()) row["height"] = Math.Max(1, Math.Round(Num(row["height"]) * target.Height / old.Height, 2));
        }
        el["x"] = Math.Round(target.X, 2); el["y"] = Math.Round(target.Y, 2);
        el["w"] = Math.Round(target.Width, 2); el["h"] = Math.Round(target.Height, 2);
    }

    // ------------------------------------------------------------------ pages

    private async Task PageActionAsync(string action, string? pageId = null)
    {
        if (!Editable || (action == "delete" && Pages.Count == 1)) return;
        pageId ??= LocalSlideDraft.Id(Page);
        await CommitTextEditAsync();
        if (!Editable || (action == "delete" && Pages.Count == 1)) return;
        var target = Pages.Select(LocalSlideDraft.Id).ToList().IndexOf(pageId);
        if (target < 0) return;
        _index = target;
        Change(() =>
        {
            if (action is "new" or "copy")
            {
                var page = action == "copy" ? (JsonObject)Page.DeepClone() : new JsonObject { ["elements"] = new JsonArray() };
                page["id"] = NewId("slide");
                if (action == "copy")
                    foreach (var el in page["elements"]!.AsArray().OfType<JsonObject>()) el["id"] = NewId((string?)el["type"] ?? "element");
                Pages.Insert(++_index, page);
            }
            else if (action == "delete")
            {
                Pages.RemoveAt(_index);
                _index = Math.Min(_index, Pages.Count - 1);
            }
            _selection.Clear();
        });
    }

    private void MovePage(int from, int to)
    {
        if (!Editable || from < 0 || to < 0 || from == to || from >= Pages.Count || to >= Pages.Count) return;
        Change(() =>
        {
            var page = Pages[from]!;
            Pages.RemoveAt(from);
            Pages.Insert(to, page);
            _index = to;
        });
    }

    // ------------------------------------------------------------------ elements

    private void Arrange(string action)
    {
        var ids = _selection.ToList();
        if (ids.Count == 0) return;
        Change(() =>
        {
            var elements = Elements;
            foreach (var id in action is "forward" or "front" ? Enumerable.Reverse(ids) : ids)
            {
                var el = Find(id);
                if (el == null) continue;
                var i = elements.IndexOf(el);
                elements.RemoveAt(i);
                var to = action switch
                {
                    "front" => elements.Count,
                    "back" => 0,
                    "forward" => Math.Min(elements.Count, i + 1),
                    _ => Math.Max(0, i - 1),
                };
                elements.Insert(to, el);
            }
        });
    }

    private void Align(string how)
    {
        var els = SelectedElements;
        if (els.Count < 2) return;
        Change(() =>
        {
            var boxes = els.Select(Box).ToList();
            var left = boxes.Min(b => b.Left); var right = boxes.Max(b => b.Right);
            var top = boxes.Min(b => b.Top); var bottom = boxes.Max(b => b.Bottom);
            for (var i = 0; i < els.Count; i++)
            {
                var b = boxes[i];
                var x = how switch { "left" => left, "right" => right - b.Width, "hcenter" => (left + right - b.Width) / 2, _ => b.X };
                var y = how switch { "top" => top, "bottom" => bottom - b.Height, "vmiddle" => (top + bottom - b.Height) / 2, _ => b.Y };
                SetBox(els[i], b.WithX(x).WithY(y));
            }
        });
    }

    private void Distribute(bool horizontal)
    {
        var els = SelectedElements;
        if (els.Count < 3) return;
        Change(() =>
        {
            var order = els.Select(e => (El: e, Box: Box(e))).OrderBy(o => horizontal ? o.Box.X : o.Box.Y).ToList();
            var start = horizontal ? order.Min(o => o.Box.Left) : order.Min(o => o.Box.Top);
            var end = horizontal ? order.Max(o => o.Box.Right) : order.Max(o => o.Box.Bottom);
            var total = order.Sum(o => horizontal ? o.Box.Width : o.Box.Height);
            var gap = (end - start - total) / (order.Count - 1);
            var pos = start;
            foreach (var (el, box) in order)
            {
                SetBox(el, horizontal ? box.WithX(pos) : box.WithY(pos));
                pos += (horizontal ? box.Width : box.Height) + gap;
            }
        });
    }

    private void DuplicateSelection()
    {
        var els = SelectedElements;
        if (els.Count == 0) return;
        var ids = new List<string>();
        Change(() =>
        {
            foreach (var el in els)
            {
                var copy = (JsonObject)el.DeepClone();
                copy["id"] = NewId((string?)el["type"] ?? "element");
                SetBox(copy, Box(copy).Translate(new Vector(16, 16)));
                Elements.Add(copy);
                ids.Add(LocalSlideDraft.Id(copy));
            }
            _selection.Clear(); _selection.AddRange(ids);
        });
    }

    private void DeleteSelection()
    {
        var ids = _selection.ToHashSet();
        if (ids.Count == 0) return;
        Change(() =>
        {
            for (var i = Elements.Count - 1; i >= 0; i--)
                if (ids.Contains(LocalSlideDraft.Id(Elements[i]))) Elements.RemoveAt(i);
            _selection.Clear();
        });
    }

    private void Nudge(double dx, double dy)
    {
        if (_selection.Count == 0) return;
        Change(() => { foreach (var el in SelectedElements) SetBox(el, Box(el).Translate(new Vector(dx, dy))); }, "nudge", refresh: false);
        BuildProperties();
    }

    private void CopySelection()
    {
        var els = SelectedElements;
        if (els.Count == 0) return;
        _copied = els.Select(el => (JsonObject)el.DeepClone()).ToList();
        var used = els.SelectMany(LocalSlideDraft.UsedAssets).ToHashSet();
        _copiedAssets = _doc.Deck["assets"]!.AsArray().OfType<JsonObject>()
            .Where(asset => used.Contains(LocalSlideDraft.Id(asset)))
            .Select(asset => (JsonObject)asset.DeepClone()).ToArray();
    }

    private void PasteElements()
    {
        if (_copied.Count == 0 || !Editable) return;
        var ids = new List<string>();
        Change(() =>
        {
            var assets = _doc.Deck["assets"]!.AsArray();
            foreach (var asset in _copiedAssets)
                if (!assets.Any(current => LocalSlideDraft.Id(current) == LocalSlideDraft.Id(asset)))
                    assets.Add(asset.DeepClone());
            foreach (var original in _copied)
            {
                var el = (JsonObject)original.DeepClone();
                el["id"] = NewId((string?)el["type"] ?? "element");
                SetBox(el, Box(el).Translate(new Vector(16, 16)));
                Elements.Add(el);
                ids.Add(LocalSlideDraft.Id(el));
            }
            _selection.Clear(); _selection.AddRange(ids);
        });
    }

    private void OpenInsertMenu() => ShowMenu(_insertButton,
    [[
        new("文本框", () => _ = Guard(() => InsertElementAsync("text"))), new("矩形", () => _ = Guard(() => InsertElementAsync("rect"))),
        new("圆角矩形", () => _ = Guard(() => InsertElementAsync("roundRect"))), new("椭圆", () => _ = Guard(() => InsertElementAsync("ellipse"))),
        new("直线", () => _ = Guard(() => InsertElementAsync("line"))), new("图片", () => _ = Guard(() => PickImageAsync(null))),
        new("表格", () => _ = Guard(() => InsertElementAsync("table"))), new("图表", () => _ = Guard(() => InsertElementAsync("chart"))),
    ]], false);

    /// <summary>New elements match the web editor: centred, with the same default sizes and contents.</summary>
    private async Task InsertElementAsync(string kind)
    {
        if (!Editable) return;
        var page = Page;
        await CommitTextEditAsync();
        if (!Editable || !ReferenceEquals(Page, page)) return;
        double width = _paper.Width, height = _paper.Height;
        JsonObject Centered(string type, double w, double h) => new()
        {
            ["id"] = NewId(type), ["type"] = type,
            ["x"] = Math.Round((width - w) / 2), ["y"] = Math.Round((height - h) / 2), ["w"] = w, ["h"] = h,
        };
        JsonObject el;
        switch (kind)
        {
            case "text":
                el = Centered("text", 400, 60);
                el["text"] = new JsonObject
                {
                    ["paragraphs"] = new JsonArray(new JsonObject { ["runs"] = new JsonArray(new JsonObject { ["text"] = "输入文字" }) }),
                    ["style"] = new JsonObject { ["size"] = 24 },
                };
                break;
            case "line":
                el = new JsonObject
                {
                    ["id"] = NewId("line"), ["type"] = "line",
                    ["x1"] = width / 2 - 150, ["y1"] = height / 2, ["x2"] = width / 2 + 150, ["y2"] = height / 2,
                    ["stroke"] = new JsonObject { ["color"] = (string?)_doc.Deck["theme"]?["textColor"] ?? "#000000", ["width"] = 2 },
                };
                break;
            case "table":
                el = Centered("table", 480, 120);
                el["columns"] = new JsonArray(160, 160, 160);
                el["border"] = new JsonObject { ["color"] = "#CBD5E1", ["width"] = 1 };
                el["style"] = new JsonObject { ["size"] = 14 };
                var rows = new JsonArray();
                for (var r = 0; r < 3; r++)
                {
                    var cells = new JsonArray();
                    for (var c = 0; c < 3; c++)
                        cells.Add(new JsonObject
                        {
                            ["text"] = new JsonObject
                            {
                                ["paragraphs"] = new JsonArray(new JsonObject
                                {
                                    ["runs"] = r == 0 ? new JsonArray(new JsonObject { ["text"] = $"标题 {c + 1}", ["bold"] = true }) : new JsonArray(),
                                }),
                            },
                        });
                    var row = new JsonObject { ["height"] = 40, ["cells"] = cells };
                    if (r == 0) row["fill"] = new JsonObject { ["type"] = "solid", ["color"] = "#F1F5F9" };
                    rows.Add(row);
                }
                el["rows"] = rows;
                break;
            case "chart":
                el = Centered("chart", 480, 300);
                el["chartType"] = "column";
                el["categories"] = new JsonArray("一季度", "二季度", "三季度", "四季度");
                el["series"] = new JsonArray(
                    new JsonObject { ["name"] = "系列 1", ["values"] = new JsonArray(12, 18, 15, 22) },
                    new JsonObject { ["name"] = "系列 2", ["values"] = new JsonArray(8, 11, 14, 16) });
                el["legend"] = "bottom";
                break;
            default:
                el = Centered("shape", 240, 140);
                el["geometry"] = kind;
                el["fill"] = new JsonObject { ["type"] = "solid", ["color"] = "#E2E8F0" };
                break;
        }
        Change(() => { Elements.Add(el); _selection.Clear(); _selection.Add(LocalSlideDraft.Id(el)); });
    }

    private Task ReplaceImageAsync() => Selected is { } el && (string?)el["type"] == "image" ? PickImageAsync(LocalSlideDraft.Id(el)) : Task.CompletedTask;

    private async Task PickImageAsync(string? replace)
    {
        await CommitTextEditAsync();
        if (!Editable) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = replace == null ? "插入图片" : "替换图片", FileTypeFilter = [FilePickerFileTypes.ImageAll] });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) await InsertFile(path, null, replace);
    }

    private async Task InsertFile(string path, Point? point, string? replace = null)
    {
        if (new FileInfo(path).Length > 32 * 1024 * 1024) throw new IOException("图片超过 32 MB");
        var bytes = await File.ReadAllBytesAsync(path, _life.Token);
        await InsertBytes(bytes, Path.GetFileName(path), point, replace);
    }

    /// <summary>Images are cached locally and uploaded by the next save that references them.</summary>
    private async Task InsertBytes(byte[] source, string name, Point? point, string? replace = null)
    {
        await CommitTextEditAsync();
        if (!Editable) return;
        var pageId = LocalSlideDraft.Id(Page);
        var image = await Task.Run(() =>
        {
            var data = SkiaImageNormalizer.Process(source, null, name);
            if (data.Error != null) throw new InvalidDataException(data.Error);
            using var bitmap = SKBitmap.Decode(data.Bytes) ?? throw new InvalidDataException("图片无法读取");
            var bytes = data.Bytes;
            var mime = data.MimeType;
            if (mime is not ("image/png" or "image/jpeg"))
            {
                using var img = SKImage.FromBitmap(bitmap); using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
                bytes = encoded.ToArray(); mime = "image/png";
            }
            if (bytes.Length > 10 * 1024 * 1024 || (long)bitmap.Width * bitmap.Height > 16000000) throw new InvalidDataException("图片不能超过 10 MB 或 1600 万像素");
            var hash = LocalSlideDraft.Hash(bytes); _doc.Draft.CacheAsset(hash, bytes);
            return (Hash: hash, Mime: mime, Width: bitmap.Width, Height: bitmap.Height);
        }, _life.Token);
        CheckAccount();
        var target = Pages.OfType<JsonObject>().FirstOrDefault(p => LocalSlideDraft.Id(p) == pageId);
        if (target == null || !Editable) return;
        var assets = _doc.Deck["assets"]!.AsArray();
        var existing = assets.OfType<JsonObject>().FirstOrDefault(a => (string?)a["sha256"] == image.Hash);
        var assetId = existing == null ? NewId("img") : LocalSlideDraft.Id(existing);
        Change(() =>
        {
            if (existing == null) assets.Add(new JsonObject { ["id"] = assetId, ["sha256"] = image.Hash, ["mime"] = image.Mime, ["width"] = image.Width, ["height"] = image.Height });
            var old = replace == null ? null : target["elements"]!.AsArray().OfType<JsonObject>().FirstOrDefault(e => LocalSlideDraft.Id(e) == replace);
            if (old != null) { old["asset"] = assetId; return; }
            double w = Math.Min(480, image.Width); var h = w * image.Height / image.Width;
            var center = point ?? new Point(_paper.Width / 2, _paper.Height / 2);
            var elementId = NewId("image");
            target["elements"]!.AsArray().Add(new JsonObject
            {
                ["id"] = elementId, ["type"] = "image", ["asset"] = assetId, ["fit"] = "cover",
                ["x"] = Math.Round(Math.Clamp(center.X - w / 2, 0, Math.Max(0, _paper.Width - w))),
                ["y"] = Math.Round(Math.Clamp(center.Y - h / 2, 0, Math.Max(0, _paper.Height - h))),
                ["w"] = Math.Round(w), ["h"] = Math.Round(h),
            });
            if (ReferenceEquals(Page, target)) { _selection.Clear(); _selection.Add(elementId); }
        });
    }

    private async Task PasteAsync()
    {
        await CommitTextEditAsync();
        if (!Editable) return;
        using var data = Clipboard == null ? null : await Clipboard.TryGetDataAsync();
        if (data != null && data.Contains(DataFormat.Bitmap) && await data.TryGetBitmapAsync() is { } bitmap)
        {
            using (bitmap) { using var stream = new MemoryStream(); bitmap.Save(stream, PngBitmapEncoderOptions.Default); await InsertBytes(stream.ToArray(), "截图.png", null); }
            return;
        }
        if (data != null && data.Contains(DataFormat.File) && (await data.TryGetFilesAsync())?.FirstOrDefault()?.TryGetLocalPath() is { } path)
        {
            await InsertFile(path, null); return;
        }
        PasteElements();
    }

    private async void OnEditorKey(object? sender, KeyEventArgs e)
    {
        if (!_doc.Loaded) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (ctrl && e.Key == Key.S) { e.Handled = true; await Guard(EnsureSynced); return; }
        if (e.Source is TextBox || FocusManager?.GetFocusedElement() is TextBox) return;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var step = shift ? 10 : 1;
        switch (e.Key)
        {
            case Key.Z when ctrl: await Guard(() => UndoAsync(shift)); break;
            case Key.Y when ctrl: await Guard(() => UndoAsync(true)); break;
            case Key.C when ctrl: CopySelection(); break;
            case Key.V when ctrl: await Guard(PasteAsync); break;
            case Key.D when ctrl: DuplicateSelection(); break;
            case Key.A when ctrl:
                _selection.Clear(); _selection.AddRange(Elements.Select(LocalSlideDraft.Id)); SelectionChanged(); break;
            case Key.Delete or Key.Back when Editable: DeleteSelection(); break;
            case Key.Escape: _selection.Clear(); SelectionChanged(); break;
            case Key.Enter when Editable && e.KeyModifiers == KeyModifiers.None && Selected is { } selected
                && ((string?)selected["type"] == "text" || (string?)selected["type"] == "shape" && selected["text"] is JsonObject):
                await Guard(() => BeginTextEditAsync(selected)); break;
            case Key.Left when Editable && _selection.Count > 0: Nudge(-step, 0); break;
            case Key.Right when Editable && _selection.Count > 0: Nudge(step, 0); break;
            case Key.Up when Editable && _selection.Count > 0: Nudge(0, -step); break;
            case Key.Down when Editable && _selection.Count > 0: Nudge(0, step); break;
            case Key.PageDown: SelectPage(_index + 1); break;
            case Key.PageUp: SelectPage(_index - 1); break;
            case Key.F5: await Guard(ShowAsync); break;
            default: return;
        }
        e.Handled = true;
    }
}
