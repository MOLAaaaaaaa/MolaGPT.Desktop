using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Microsoft.Web.WebView2.Core;
using MolaGPT.App.Rendering.Canvas;
using MolaGPT.Desktop.Services;

namespace MolaGPT.App.Rendering;

/// <summary>
/// Editing text on the page uses the web editor's TextEditor (contenteditable, per-run styles,
/// styling the selected characters) in a WebView that covers the page only while text is edited.
/// The native surface is created on demand and parked when no text is being edited.
/// </summary>
internal sealed class SlidesTextEditor
{
    private const string Origin = "https://slides-edit.molagpt.local";
    private readonly Panel _host;
    private readonly string _presentationId;
    private readonly SlidesFontPack _fonts;
    private readonly Func<string, string?> _asset;
    private CanvasWebView? _view;
    private string? _fontSet;
    private Task<CoreWebView2>? _loading;
    private TaskCompletionSource? _ready;
    private TaskCompletionSource<JsonObject?>? _done;
    private readonly Dictionary<int, TaskCompletionSource<bool>> _applies = new();
    private int _sequence;
    private bool _started, _finishRequested;

    /// <param name="asset">Image content hash → cached file, for the images on the page.</param>
    public SlidesTextEditor(Panel host, string presentationId, SlidesFontPack fonts, Func<string, string?> asset)
    {
        _host = host;
        _presentationId = presentationId;
        _fonts = fonts;
        _asset = asset;
    }

    public bool Active => _done is { Task.IsCompleted: false };

    /// <summary>Raised when editing ends from inside the page (Escape, a click outside the text).</summary>
    public event Action? Ended;

    private async Task<CoreWebView2> LoadAsync(CanvasWebView view)
    {
        var core = await view.Ready;
        if (!ReferenceEquals(view, _view)) throw new OperationCanceledException();
        core.ProcessFailed += (_, e) =>
        {
            if (!ReferenceEquals(view, _view)) return;
            DiagnosticLog.Write("slides", $"text_webview_process presentation={_presentationId} kind={e.ProcessFailedKind} reason={e.Reason} exit={e.ExitCode}");
        };
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.AddWebResourceRequestedFilter(Origin + "/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) => e.Response = Serve(core.Environment, new Uri(e.Request.Uri).AbsolutePath);
        core.WebMessageReceived += (_, e) =>
        {
            if (ReferenceEquals(view, _view)) Receive(JsonNode.Parse(e.WebMessageAsJson)!.AsObject());
        };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            core.NavigationCompleted -= Completed;
            if (e.IsSuccess) loaded.TrySetResult();
            else
            {
                DiagnosticLog.Write("slides", $"text_webview_navigation presentation={_presentationId} status={e.WebErrorStatus}");
                loaded.TrySetException(new InvalidOperationException("无法载入文字编辑"));
            }
        }
        core.NavigationCompleted += Completed;
        core.Navigate(Origin + "/textedit.html");
        await loaded.Task;
        return core;
    }

    private CoreWebView2WebResourceResponse Serve(CoreWebView2Environment environment, string path)
    {
        (Stream? Body, string Type) content = path switch
        {
            "/textedit.html" => (Resource("Slides.TextEdit.html"), "text/html; charset=utf-8"),
            "/textedit.js" => (Resource("Slides.TextEdit.js"), "text/javascript; charset=utf-8"),
            _ when path.StartsWith("/fonts/", StringComparison.Ordinal) =>
                (_fonts.Available().FirstOrDefault(f => f.Face.File == path[7..]) is { Path: { } font } ? File.OpenRead(font) : null, "font/ttf"),
            _ when path.StartsWith("/assets/", StringComparison.Ordinal) => ServeAsset(path[8..]),
            _ => (null, ""),
        };
        return content.Body == null
            ? environment.CreateWebResourceResponse(null, 404, "Not Found", "")
            : environment.CreateWebResourceResponse(content.Body, 200, "OK", "Content-Type: " + content.Type);
    }

    private (Stream? Body, string Type) ServeAsset(string name)
    {
        var svg = name.EndsWith(".svg", StringComparison.Ordinal);
        var hash = svg ? name[..^4] : name;
        var file = _asset(hash);
        return (file is not null && File.Exists(file) ? File.OpenRead(file) : null,
            svg ? "image/svg+xml" : "application/octet-stream");
    }

    private static Stream Resource(string name) => typeof(SlidesTextEditor).Assembly.GetManifestResourceStream(name)!;

    private void Receive(JsonObject message)
    {
        switch ((string?)message["type"])
        {
            case "ready":
                _ready?.TrySetResult();
                break;
            case "applied" when _applies.Remove((int)message["id"]!, out var apply):
                apply.TrySetResult((bool)message["ok"]!);
                break;
            case "done":
                _ready?.TrySetResult();
                if (_done is { Task.IsCompleted: false } done)
                {
                    done.TrySetResult((bool)message["changed"]! ? message["text"] as JsonObject : null);
                    Ended?.Invoke();
                }
                break;
        }
    }

    /// <summary>Shows the page at <paramref name="bounds"/> with the element's text open for editing.</summary>
    /// <param name="slide">The page as it is now; images are referenced by content hash.</param>
    /// <param name="scale">Device-independent pixels per point.</param>
    public async Task StartAsync(JsonObject deck, JsonObject slide, string elementId, Rect bounds, double scale, CancellationToken ct,
        string? backgroundSvg)
    {
        var available = _fonts.Available().ToArray();
        var fontSet = string.Join(',', available.Select(font => font.Face.File));
        // The bundled editor registers its initial fonts only once per document.
        if (_fontSet != fontSet) { Reset(); _fontSet = fontSet; }
        if (_view is null)
        {
            _view = new CanvasWebView(CanvasEnvironment.GetAsync)
            {
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, AllowSuspend = true,
            };
            _view.Park();
            _host.Children.Insert(1, _view);
        }
        var bg = _host.TryFindResource("Color.Bg.Sunken", _host.ActualThemeVariant, out var val) && val is Color c
            ? c
            : (_host.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark ? Color.Parse("#131316") : Colors.White);
        _view.SetBackground(bg);
        var view = _view;
        view.RenderOffstage = true;
        _started = _finishRequested = false;
        var ready = _ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = _done = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var core = await (_loading ??= LoadAsync(view)).WaitAsync(TimeSpan.FromSeconds(10), ct);
        if (done.Task.IsCompleted) return;
        var used = LocalSlideDraft.UsedAssets(slide);
        var assets = new JsonObject();
        foreach (var asset in deck["assets"]!.AsArray().OfType<JsonObject>().Where(a => used.Contains(LocalSlideDraft.Id(a))))
        {
            var suffix = (string?)asset["mime"] == "image/svg+xml" ? ".svg" : "";
            assets[LocalSlideDraft.Id(asset)] = Origin + "/assets/" + (string?)asset["sha256"] + suffix;
        }
        var fonts = new JsonArray(available.Select(f => (JsonNode)new JsonObject
        {
            ["family"] = f.Face.Family, ["bold"] = f.Face.Bold, ["url"] = Origin + "/fonts/" + f.Face.File,
        }).ToArray());
        var page = new JsonObject
        {
            ["schemaVersion"] = deck["schemaVersion"]?.DeepClone(),
            ["title"] = deck["title"]?.DeepClone(),
            ["size"] = deck["size"]!.DeepClone(),
            ["theme"] = deck["theme"]!.DeepClone(),
            ["assets"] = deck["assets"]!.DeepClone(),
            ["slides"] = new JsonArray(slide.DeepClone()),
        };
        view.Width = bounds.Width;
        view.Height = bounds.Height;
        _started = true;
        core.PostWebMessageAsJson(new JsonObject
        {
            ["type"] = "start", ["deck"] = page, ["elementId"] = elementId, ["scale"] = scale, ["assets"] = assets, ["fonts"] = fonts,
            ["backgroundSvg"] = backgroundSvg
        }.ToJsonString());
        // Ready comes once the page has painted with its fonts and images.
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        if (done.Task.IsCompleted) return;
        view.Margin = new Thickness(bounds.X, bounds.Y, 0, 0);
        view.FocusPage();
    }

    /// <summary>Applies a style to the selected characters; false when nothing is selected.</summary>
    public async Task<bool> ApplyToSelectionAsync(JsonObject style)
    {
        if (!Active || _loading is not { IsCompletedSuccessfully: true } loading) return false;
        var id = ++_sequence;
        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _applies[id] = applied;
        try
        {
            loading.Result.PostWebMessageAsJson(new JsonObject { ["type"] = "apply", ["id"] = id, ["style"] = style }.ToJsonString());
            return await applied.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { _applies.Remove(id); }
    }

    /// <summary>
    /// Ends editing. Returns the new text body, or null when nothing changed. The page stays on
    /// screen until <see cref="Hide"/>, so the caller can first draw the edit underneath it.
    /// </summary>
    public async Task<JsonObject?> FinishAsync()
    {
        if (_done is not { } done) return null;
        if (!done.Task.IsCompleted && !_finishRequested)
        {
            _finishRequested = true;
            if (_started && _loading is { IsCompletedSuccessfully: true } loading)
                loading.Result.PostWebMessageAsJson("""{"type":"finish"}""");
            else if (!_started) { done.TrySetResult(null); Hide(); }
        }
        var text = await done.Task;
        if (ReferenceEquals(_done, done)) _done = null;
        return text;
    }

    /// <summary>Takes the page off screen, unless editing has started again meanwhile.</summary>
    public void Hide()
    {
        if (!Active && _view is { } view) { view.Park(); view.RenderOffstage = false; }
    }

    public void Reset()
    {
        _done?.TrySetResult(null);
        _ready?.TrySetResult();
        _done = null; _ready = null;
        foreach (var apply in _applies.Values) apply.TrySetResult(false);
        _applies.Clear();
        if (_view is { } view) _host.Children.Remove(view);
        _view = null; _loading = null; _fontSet = null;
    }
}
