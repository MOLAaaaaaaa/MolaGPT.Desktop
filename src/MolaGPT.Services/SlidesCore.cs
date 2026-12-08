using System.Text.Json.Nodes;
using Jint;
using Jint.Native;

namespace MolaGPT.Desktop.Services;

/// <summary>
/// The slides repository's renderer, diff and merge (Resources/slides-core.js) running in Jint,
/// so the desktop editor lays out, saves and merges exactly like the web editor and the server.
/// </summary>
public sealed class SlidesCore
{
    private readonly object _gate = new();
    private Engine? _engine;
    private JsValue? _slideSvg, _slideSvgWithVectors, _diff, _replay, _runLogFeed, _runLogDrop;
    private bool _mathLoaded;

    public static bool NeedsExtendedLayout(string layout, string slide) =>
        slide.Contains("\"type\":\"math\"", StringComparison.Ordinal)
        || slide.Contains("\"type\":\"path\"", StringComparison.Ordinal)
        || layout.Contains("\"fonts\":[", StringComparison.Ordinal);

    /// <summary>Page SVG with fonts named "MolaSlides …" and images referenced as asset:&lt;id&gt;.</summary>
    public string Svg(string layout, string slide, string? hideTextOf = null)
    {
        if (hideTextOf is null && !NeedsExtendedLayout(layout, slide))
            return Call(() => _slideSvg!, layout, slide).AsString();
        var hasMath = slide.Contains("\"type\":\"math\"", StringComparison.Ordinal);
        return Call(() =>
        {
            if (_slideSvgWithVectors is null)
            {
                _engine!.Execute(ReadResource("Slides.Vectors.js"));
                _slideSvgWithVectors = _engine.GetValue("molaSlidesSvgWithVectors");
            }
            if (hasMath && !_mathLoaded)
            {
                _engine!.Execute(ReadResource("Slides.Math.js"));
                _mathLoaded = true;
            }
            return _slideSvgWithVectors;
        }, layout, slide, hideTextOf ?? "").AsString();
    }

    public JsonArray Diff(JsonObject from, JsonObject to) =>
        JsonNode.Parse(Call(() => _diff!, from.ToJsonString(), to.ToJsonString()).AsString())!.AsArray();

    /// <summary>Replays the local edits (ops relative to <paramref name="base"/>) onto the latest version.</summary>
    public JsonObject Replay(JsonObject latest, JsonArray ops, JsonObject @base) =>
        JsonNode.Parse(Call(() => _replay!, latest.ToJsonString(), ops.ToJsonString(), @base.ToJsonString()).AsString())!.AsObject();

    /// <summary>
    /// Accumulates a reply's run log (stream_runs.php, SSE text) with the web editor's parser:
    /// entries (model text and tool steps), the live phase, and presentation revisions seen.
    /// </summary>
    public JsonObject RunLogFeed(string run, string data) =>
        JsonNode.Parse(Call(() => _runLogFeed!, run, data).AsString())!.AsObject();

    public void RunLogDrop(string run) => Call(() => _runLogDrop!, run);

    public static string Layout(JsonObject deck)
    {
        var layout = new JsonObject { ["size"] = deck["size"]!.DeepClone(), ["theme"] = deck["theme"]!.DeepClone() };
        if (deck["fonts"] is JsonArray { Count: > 0 } fonts) layout["fonts"] = fonts.DeepClone();
        return layout.ToJsonString();
    }

    private JsValue Call(Func<JsValue> function, params string[] args)
    {
        lock (_gate)
        {
            if (_engine is null)
            {
                _engine = new Engine(options => options.TimeoutInterval(TimeSpan.FromSeconds(15))).Execute(ReadResource("Slides.Core.js"));
                var core = _engine.GetValue("MolaSlidesCore").AsObject();
                _slideSvg = core.Get("slideSvg");
                _diff = core.Get("diff");
                _replay = core.Get("replay");
                _runLogFeed = core.Get("runLogFeed");
                _runLogDrop = core.Get("runLogDrop");
            }
            return _engine.Invoke(function(), args.Cast<object>().ToArray());
        }
    }

    private static string ReadResource(string name)
    {
        using var stream = typeof(SlidesCore).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
