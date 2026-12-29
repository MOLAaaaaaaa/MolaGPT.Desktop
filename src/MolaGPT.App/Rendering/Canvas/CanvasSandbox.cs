using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MolaGPT.App.Rendering.Canvas;

/// <summary>Colours a canvas page inherits, as CSS custom properties.</summary>
internal sealed record CanvasTheme(bool Dark, IReadOnlyList<KeyValuePair<string, string>> Variables)
{
    public string Style()
    {
        var sb = new StringBuilder("<style id=\"mola-theme\">:root{color-scheme:");
        sb.Append(Dark ? "dark" : "light").Append(';');
        foreach (var (name, value) in Variables) sb.Append(name).Append(':').Append(value).Append(';');
        sb.Append("}html,body{background:var(--mola-bg);color:var(--mola-text);")
          .Append("font-family:\"Segoe UI\",\"Microsoft YaHei UI\",\"PingFang SC\",system-ui,sans-serif;}</style>");
        return sb.ToString();
    }

    public string Script() =>
        "window.__molaTheme&&window.__molaTheme(" + JsonSerializer.Serialize(new
        {
            scheme = Dark ? "dark" : "light",
            vars = Variables.ToDictionary(v => v.Key, v => v.Value),
        }) + ");";
}

/// <summary>What was loaded from outside, and what was refused — shown under
/// the canvas so the page's network behaviour is never invisible.</summary>
internal sealed class CanvasTraffic
{
    public HashSet<string> LoadedHosts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> BlockedHosts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Loaded { get; set; }
    public int Blocked { get; set; }
    public int Failed { get; set; }
}

/// <summary>
/// Serves canvas documents and polices everything a page tries to reach.
///
/// Each artifact gets its own origin (<c>https://c-{key}.example</c>) served
/// from memory. A real origin is what makes localStorage work — a page loaded
/// with NavigateToString has an opaque origin and every storage call throws —
/// and a per-artifact one keeps two pages' storage apart. The CSP travels as a
/// response header, ahead of anything the page itself declares.
///
/// One label directly under <c>.example</c>, so every artifact is its own site.
/// Under a shared parent (they used to be <c>c-{key}.mola-canvas.example</c>) a
/// page could set a cookie for the parent domain and every other artifact, in
/// any conversation, would read it; a cookie for a bare <c>.example</c> is
/// refused like any other public suffix. Separate sites also get separate
/// renderer processes, so one hung page does not stall the next.
/// </summary>
internal sealed class CanvasSandbox
{
    public const string HostSuffix = ".example";
    private const string LegacyHostSuffix = ".mola-canvas.example";
    private const string StorageMigrationPath = "/.mola-storage-migration";

    private static readonly string CdnSources = string.Join(' ', CdnProxy.AllowedHosts.Select(h => "https://" + h));

    // Pages may pull libraries from the allowed CDNs and talk to them (module
    // imports, data files); nothing else leaves the machine. unsafe-eval is for
    // libraries that compile templates at runtime (Vue, Alpine, math.js).
    private static readonly string Csp =
        "default-src 'none'; " +
        $"script-src 'self' 'unsafe-inline' 'unsafe-eval' blob: {CdnSources}; " +
        $"style-src 'self' 'unsafe-inline' {CdnSources}; " +
        $"font-src 'self' data: {CdnSources}; " +
        $"img-src 'self' data: blob: {CdnSources}; " +
        "media-src 'self' data: blob:; " +
        $"connect-src 'self' {CdnSources}; " +
        "worker-src 'self' blob:; child-src blob:; frame-src 'none'; object-src 'none'; " +
        "base-uri 'self'; form-action 'none'; manifest-src 'none'";

    private string? _currentHtml;
    private CoreWebView2? _core;
    private string? _currentHost;
    private string? _currentUrl;
    private long _navigationSequence;
    private ulong? _navigationId;
    private TaskCompletionSource? _loading;
    private CancellationTokenSource? _pageRequests;

    private void CancelPageRequests()
    {
        _pageRequests?.Cancel();
        _pageRequests?.Dispose();
        _pageRequests = null;
    }

    public CanvasTraffic Traffic { get; private set; } = new();

    /// <summary>The page threw (script error, failed library load).</summary>
    public event EventHandler<string>? PageError;

    /// <summary>A request was served or refused; the counters changed.</summary>
    public event EventHandler? TrafficChanged;

    /// <summary>A diagram's zoom changed (1 = natural size).</summary>
    public event EventHandler<double>? ZoomChanged;

    public void Attach(CoreWebView2 core)
    {
        if (ReferenceEquals(core, _core)) return;
        Detach();
        _core = core;

        var settings = core.Settings;
        settings.AreDevToolsEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = true;
        settings.AreDefaultScriptDialogsEnabled = true;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;

        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
        core.NavigationStarting += OnNavigationStarting;
        core.DOMContentLoaded += OnDomContentLoaded;
        core.NavigationCompleted += OnNavigationCompleted;
        core.NewWindowRequested += OnNewWindowRequested;
        core.DownloadStarting += OnDownloadStarting;
        core.PermissionRequested += OnPermissionRequested;
        core.WebMessageReceived += OnWebMessageReceived;
    }

    public void Detach()
    {
        if (_core is not { } core) return;
        CancelPageRequests();
        _core = null;
        _loading?.TrySetResult();
        _loading = null;
        _currentHtml = null;
        _currentHost = null;
        _currentUrl = null;
        _navigationId = null;

        core.WebResourceRequested -= OnWebResourceRequested;
        core.NavigationStarting -= OnNavigationStarting;
        core.DOMContentLoaded -= OnDomContentLoaded;
        core.NavigationCompleted -= OnNavigationCompleted;
        core.NewWindowRequested -= OnNewWindowRequested;
        core.DownloadStarting -= OnDownloadStarting;
        core.PermissionRequested -= OnPermissionRequested;
        core.WebMessageReceived -= OnWebMessageReceived;
    }

    private void OnDomContentLoaded(object? sender, CoreWebView2DOMContentLoadedEventArgs e) =>
        OnPageLoaded(e.NavigationId);

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e) =>
        OnPageLoaded(e.NavigationId);

    private static void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e) =>
        e.Cancel = true;

    private static void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e) =>
        e.State = CoreWebView2PermissionState.Deny;

    /// <param name="originKey">Stable per logical artifact, so its storage
    /// survives new versions and app restarts.</param>
    /// <returns>Completes when the page's DOM is ready — the point where
    /// showing it no longer means showing an empty rectangle.</returns>
    public async Task Show(string originKey, string html)
    {
        if (_core is not { } core) return;
        CancelPageRequests();
        _pageRequests = new CancellationTokenSource();
        var ct = _pageRequests.Token;
        var host = "c-" + originKey + HostSuffix;
        _currentHtml = null;
        _currentHost = host;
        Traffic = new CanvasTraffic();
        TrafficChanged?.Invoke(this, EventArgs.Empty);

        await ImportLegacyStorageAsync(core, originKey, host, ct);
        if (ct.IsCancellationRequested) return;

        _currentHtml = html;
        // The query only defeats the page cache; the document is served from memory.
        await Navigate(core, $"https://{host}/?v={++_navigationSequence}");
    }

    private Task Navigate(CoreWebView2 core, string url)
    {
        _loading?.TrySetResult();
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _loading = loading;
        _currentUrl = url;
        _navigationId = null;
        core.Navigate(url);
        return loading.Task;
    }

    private async Task ImportLegacyStorageAsync(CoreWebView2 core, string key, string host, CancellationToken ct)
    {
        // Keep the marker beside the browser profile, where clearing an individual
        // page's localStorage cannot cause deliberately deleted data to reappear.
        var markers = Path.Combine(core.Environment.UserDataFolder, "mola-storage-migrations");
        var marker = Path.Combine(markers, host);
        if (File.Exists(marker)) return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        try
        {
            // Load empty, first-party documents so no artifact script runs during
            // the copy and each page sees its own unpartitioned localStorage.
            var legacyUrl = $"https://c-{key}{LegacyHostSuffix}{StorageMigrationPath}?v={++_navigationSequence}";
            await Navigate(core, legacyUrl).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            var json = await core.ExecuteScriptAsync(
                $"location.href === {JsonSerializer.Serialize(legacyUrl)} " +
                "? Object.keys(localStorage).map(key => [key, localStorage.getItem(key)]) : null").WaitAsync(token);
            using var entries = JsonDocument.Parse(json);
            if (entries.RootElement.ValueKind != JsonValueKind.Array) return;
            if (entries.RootElement.GetArrayLength() > 0)
            {
                var newUrl = $"https://{host}{StorageMigrationPath}?v={++_navigationSequence}";
                await Navigate(core, newUrl).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                var values = JsonSerializer.Serialize(entries.RootElement);
                var copied = await core.ExecuteScriptAsync(
                    $"(() => {{ if (location.href !== {JsonSerializer.Serialize(newUrl)}) return false; " +
                    $"for (const [key, value] of {values}) " +
                    "if (localStorage.getItem(key) === null) localStorage.setItem(key, value); return true; })()")
                    .WaitAsync(token);
                if (copied != "true") return;
            }

            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(markers);
            File.WriteAllText(marker, string.Empty);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Debug.WriteLine($"Canvas storage migration failed: {ex.Message}");
        }
    }

    private void OnPageLoaded(ulong navigationId)
    {
        // Only the page that was asked for: the about:blank a hidden canvas
        // navigated to can finish after the next page has been requested.
        if (_core is null || navigationId != _navigationId) return;
        if (_currentHtml is null)
        {
            if (!string.Equals(_core.Source, _currentUrl, StringComparison.Ordinal)) return;
        }
        else if (!Uri.TryCreate(_core.Source, UriKind.Absolute, out var source)
                 || !string.Equals(source.Host, _currentHost, StringComparison.OrdinalIgnoreCase)) return;

        _loading?.TrySetResult();
    }

    /// <summary>Stops the running page (timers, audio, animation frames) while
    /// the canvas shows something native instead.</summary>
    public void Blank()
    {
        CancelPageRequests();
        _loading?.TrySetResult();
        _loading = null;
        _currentHost = null;
        _currentHtml = null;
        _currentUrl = null;
        _navigationId = null;
        try
        {
            _core?.Navigate("about:blank");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
        }
    }

    public void ApplyTheme(CanvasTheme theme)
    {
        if (_core is null || _currentHost is null) return;
        _ = _core.ExecuteScriptAsync(theme.Script());
    }

    /// <summary>Drives the diagram stage of <see cref="BuildMermaid"/>; a page
    /// without one ignores it.</summary>
    public void ZoomBy(double factor) =>
        RunZoom("by(" + factor.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");

    public void ToggleFit() => RunZoom("toggle()");

    private void RunZoom(string call)
    {
        if (_core is null || _currentHost is null) return;
        _ = _core.ExecuteScriptAsync("window.__molaZoom&&window.__molaZoom." + call);
    }

    // ---- documents ------------------------------------------------------------------

    /// <summary>
    /// Re-assembles the model's page with our head first: charset, viewport,
    /// theme variables and the error bridge, then the page's own head. The
    /// page's html/body attributes are kept; everything else it wrote is used
    /// as written.
    /// </summary>
    public static string BuildHtml(string source, CanvasTheme theme)
    {
        var (htmlAttributes, userHead, bodyAttributes, body) = HtmlDocumentShell.Extract(source);

        return "<!doctype html><html" + htmlAttributes + "><head><meta charset=\"utf-8\">"
               + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
               + theme.Style() + RuntimeScript + userHead
               + "</head><body" + bodyAttributes + ">" + body + "</body></html>";
    }

    /// <summary>
    /// A diagram on a pan-and-zoom stage: drawn at its natural size, framed to
    /// fit, then moved by a CSS transform. Zooming the page instead would scale
    /// the error box with it, and fitting by max-width:100% left a tall chart
    /// as a strip to scroll past.
    /// </summary>
    public static string BuildMermaid(string source, CanvasTheme theme)
    {
        var diagram = JsonSerializer.Serialize(source);
        var mermaidTheme = theme.Dark ? "dark" : "neutral";
        return "<!doctype html><html><head><meta charset=\"utf-8\">"
               + theme.Style() + RuntimeScript
               + "<style>html,body{height:100%;margin:0;overflow:hidden}"
               + "body{cursor:grab;user-select:none;touch-action:none}body.mola-drag{cursor:grabbing}"
               + "#diagram{position:absolute;left:0;top:0;margin:0;transform-origin:0 0;visibility:hidden}</style>"
               + "</head><body><pre class=\"mermaid\" id=\"diagram\"></pre>"
               + "<script>document.getElementById('diagram').textContent=" + diagram + ";</script>"
               + ZoomScript
               + "<script src=\"/_mola/mermaid.min.js\"></script>"
               // Without the library the source stays on screen as text.
               + "<script>if(!window.mermaid){__molaZoom.fit();}else{"
               + "mermaid.initialize({startOnLoad:false,securityLevel:'strict',theme:'" + mermaidTheme + "'});"
               + "mermaid.run({nodes:[document.getElementById('diagram')]})"
               + ".then(function(){__molaZoom.fit();},function(e){__molaZoom.fit();throw e;});}</script>"
               + "</body></html>";
    }

    /// <summary>Wheel zooms around the pointer, a drag pans, a double click
    /// toggles fit ↔ 100%; the host's toolbar drives the same functions and
    /// hears the scale back. Mirrors <see cref="ImageMarkupView"/>.</summary>
    private const string ZoomScript = """
<script>(function(){
var post=function(m){try{window.chrome.webview.postMessage(JSON.stringify(m));}catch(e){}};
var d=document.getElementById('diagram'),s=1,x=0,y=0,fitted=true,drag=null,pad=20;
var apply=function(){d.style.transform='translate('+x+'px,'+y+'px) scale('+s+')';post({type:'zoom',scale:s,fitted:fitted});};
var axis=function(o,ext,vp){return ext+2*pad<=vp?(vp-ext)/2:Math.min(pad,Math.max(vp-ext-pad,o));};
var clamp=function(){x=axis(x,d.offsetWidth*s,innerWidth);y=axis(y,d.offsetHeight*s,innerHeight);};
var fitScale=function(){var w=d.offsetWidth,h=d.offsetHeight;if(!w||!h){return 1;}return Math.max(0.02,Math.min(1,(innerWidth-2*pad)/w,(innerHeight-2*pad)/h));};
var fit=function(){
var svg=d.querySelector('svg');
if(svg&&svg.viewBox&&svg.viewBox.baseVal&&svg.viewBox.baseVal.width){var vb=svg.viewBox.baseVal;svg.style.maxWidth='none';svg.setAttribute('width',vb.width);svg.setAttribute('height',vb.height);}
s=fitScale();fitted=true;x=(innerWidth-d.offsetWidth*s)/2;y=(innerHeight-d.offsetHeight*s)/2;d.style.visibility='visible';apply();};
var zoomAt=function(n,cx,cy){n=Math.min(16,Math.max(Math.min(fitScale(),1)/2,n));var f=n/s;x=cx-(cx-x)*f;y=cy-(cy-y)*f;s=n;fitted=false;clamp();apply();};
window.__molaZoom={fit:fit,
by:function(f){zoomAt(s*f,innerWidth/2,innerHeight/2);},
toggle:function(){if(fitted&&Math.abs(s-1)>0.001){zoomAt(1,innerWidth/2,innerHeight/2);}else{fit();}}};
addEventListener('wheel',function(e){e.preventDefault();var dy=e.deltaMode===1?e.deltaY*33:e.deltaY;zoomAt(s*Math.pow(1.2,Math.max(-1,Math.min(1,-dy/100))),e.clientX,e.clientY);},{passive:false});
addEventListener('dblclick',function(e){if(fitted&&Math.abs(s-1)>0.001){zoomAt(1,e.clientX,e.clientY);}else{fit();}});
addEventListener('pointerdown',function(e){if(e.button>1){return;}drag={sx:e.clientX,sy:e.clientY,x:x,y:y};document.body.classList.add('mola-drag');try{document.body.setPointerCapture(e.pointerId);}catch(_){}});
addEventListener('pointermove',function(e){if(!drag){return;}x=drag.x+e.clientX-drag.sx;y=drag.y+e.clientY-drag.sy;fitted=false;clamp();apply();});
var end=function(){drag=null;document.body.classList.remove('mola-drag');};
addEventListener('pointerup',end);addEventListener('pointercancel',end);
addEventListener('resize',function(){if(fitted){fit();}else{clamp();apply();}});
})();</script>
""";

    /// <summary>Reports errors to the host (and shows them in the page, so a
    /// broken page says so instead of sitting blank), and lets the host restyle
    /// the page when the app's theme changes without reloading it.</summary>
    private const string RuntimeScript = """
<script>(function(){
var post=function(m){try{window.chrome.webview.postMessage(JSON.stringify(m));}catch(e){}};
var box=null;
var show=function(text){try{
if(!document.body){return;}
if(!box){box=document.createElement('div');box.setAttribute('data-mola-error','');
box.style.cssText='position:fixed;left:12px;right:12px;bottom:12px;z-index:2147483647;max-height:40vh;overflow:auto;padding:10px 12px;border-radius:8px;font:12px/1.5 Consolas,monospace;white-space:pre-wrap;background:var(--mola-danger-bg,#fdecec);color:var(--mola-danger-fg,#8a1c1c);border:1px solid var(--mola-danger-border,#e8b0b0)';
box.onclick=function(){box.remove();box=null;};document.body.appendChild(box);}
box.textContent=(box.textContent?box.textContent+'\n':'')+text;}catch(e){}};
var report=function(text){text=String(text||'未知错误');post({type:'error',message:text});show(text);};
window.addEventListener('error',function(e){
var t=e.target;
if(t&&t!==window&&(t.tagName==='SCRIPT'||t.tagName==='LINK')){report('资源加载失败：'+(t.src||t.href));return;}
if(t&&t!==window){return;}
report((e.error&&e.error.stack)||e.message);},true);
window.addEventListener('unhandledrejection',function(e){var r=e.reason;report((r&&r.stack)||r);});
document.addEventListener('securitypolicyviolation',function(e){post({type:'blocked',uri:String(e.blockedURI||'')});});
window.__molaTheme=function(t){var r=document.documentElement;r.style.colorScheme=t.scheme;for(var k in t.vars){r.style.setProperty(k,t.vars[k]);}};
})();</script>
""";

    // ---- request policy -----------------------------------------------------------------

    private async void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (_core is not { } core) return;
        if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri)) return;

        if (uri.Host.EndsWith(HostSuffix, StringComparison.OrdinalIgnoreCase))
        {
            e.Response = ServeLocal(core, uri);
            return;
        }

        if (uri.Scheme is not ("http" or "https")) return;

        if (_pageRequests is null || !CdnProxy.IsAllowed(uri))
        {
            Traffic.Blocked++;
            Traffic.BlockedHosts.Add(uri.Host);
            TrafficChanged?.Invoke(this, EventArgs.Empty);
            e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked", "Content-Type: text/plain");
            return;
        }

        var traffic = Traffic;
        var ct = _pageRequests.Token;
        var deferral = e.GetDeferral();
        try
        {
            // Completing an abandoned deferral without a response would let WebView2 fetch it.
            e.Response = core.Environment.CreateWebResourceResponse(null, 410, "Gone", "Content-Type: text/plain");
            var response = await CdnProxy.FetchAsync(uri, ct);
            ct.ThrowIfCancellationRequested();
            if (response is null)
            {
                traffic.Failed++;
                e.Response = core.Environment.CreateWebResourceResponse(null, 502, "Unreachable", "Content-Type: text/plain");
            }
            else
            {
                traffic.Loaded++;
                traffic.LoadedHosts.Add(uri.Host);
                e.Response = core.Environment.CreateWebResourceResponse(
                    new MemoryStream(response.Body), 200, "OK",
                    $"Content-Type: {response.ContentType}\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: max-age=86400");
            }

            if (ReferenceEquals(traffic, Traffic)) TrafficChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // The page went away while we were fetching.
        }
        finally
        {
            try { deferral.Complete(); }
            catch (Exception ex) when (ct.IsCancellationRequested
                && ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
    }

    private CoreWebView2WebResourceResponse ServeLocal(CoreWebView2 core, Uri uri)
    {
        var path = uri.AbsolutePath;
        if (path == StorageMigrationPath && _currentHtml is null && uri.AbsoluteUri == _currentUrl)
        {
            return core.Environment.CreateWebResourceResponse(
                new MemoryStream("<!doctype html><meta charset=utf-8>"u8.ToArray()), 200, "OK",
                "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Security-Policy: default-src 'none'");
        }

        if (path is "/" or "/index.html" && _currentHtml is { } html
            && string.Equals(uri.Host, _currentHost, StringComparison.OrdinalIgnoreCase))
        {
            return core.Environment.CreateWebResourceResponse(
                new MemoryStream(Encoding.UTF8.GetBytes(html)), 200, "OK",
                "Content-Type: text/html; charset=utf-8\r\n"
                + "Cache-Control: no-store\r\n"
                + "Content-Security-Policy: " + Csp);
        }

        if (path.StartsWith("/_mola/", StringComparison.Ordinal))
        {
            var name = Path.GetFileName(path);
            var file = Path.Combine(AppContext.BaseDirectory, "Assets", "vendor", name);
            if (name.Length > 0 && File.Exists(file))
            {
                return core.Environment.CreateWebResourceResponse(
                    File.OpenRead(file), 200, "OK",
                    "Content-Type: application/javascript; charset=utf-8\r\nCache-Control: max-age=86400");
            }
        }

        return core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "Content-Type: text/plain");
    }

    /// <summary>A page cannot navigate itself anywhere. A link the user
    /// actually clicked opens in their browser instead.</summary>
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)) { e.Cancel = true; return; }
        if (uri.Host.EndsWith(HostSuffix, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(e.Uri, _currentUrl, StringComparison.Ordinal)) _navigationId = e.NavigationId;
            else if (_currentHtml is null || !string.Equals(uri.Host, _currentHost, StringComparison.OrdinalIgnoreCase))
                e.Cancel = true;
            return;
        }
        if (e.Uri.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase)) return;

        e.Cancel = true;
        if (e.IsUserInitiated) OpenExternally(uri);
    }

    private static void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.IsUserInitiated && Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)) OpenExternally(uri);
    }

    private static void OpenExternally(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https")) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var document = JsonDocument.Parse(e.TryGetWebMessageAsString());
            var root = document.RootElement;
            var type = root.TryGetProperty("type", out var typeNode) ? typeNode.GetString() : null;
            if (type == "error" && root.TryGetProperty("message", out var message))
            {
                PageError?.Invoke(this, message.GetString() ?? string.Empty);
            }
            else if (type == "zoom" && root.TryGetProperty("scale", out var scale) && scale.TryGetDouble(out var value))
            {
                ZoomChanged?.Invoke(this, value);
            }
            else if (type == "blocked" && root.TryGetProperty("uri", out var blocked))
            {
                // The CSP stops these inside the page, before any request exists
                // for the resource filter to see; the page reports them itself.
                Traffic.Blocked++;
                if (Uri.TryCreate(blocked.GetString(), UriKind.Absolute, out var uri) && uri.Host.Length > 0)
                    Traffic.BlockedHosts.Add(uri.Host);
                TrafficChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
        }
    }
}
