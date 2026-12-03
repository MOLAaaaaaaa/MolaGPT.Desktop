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
    private JsValue? _slideSvg, _diff, _replay, _runLogFeed, _runLogDrop;

    /// <summary>Page SVG with fonts named "MolaSlides …" and images referenced as asset:&lt;id&gt;.</summary>
    public string Svg(string layout, string slide) => Call(() => _slideSvg!, layout, slide).AsString();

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

    public static string Layout(JsonObject deck) =>
        new JsonObject { ["size"] = deck["size"]!.DeepClone(), ["theme"] = deck["theme"]!.DeepClone() }.ToJsonString();

    private JsValue Call(Func<JsValue> function, params string[] args)
    {
        lock (_gate)
        {
            if (_engine is null)
            {
                using var stream = typeof(SlidesCore).Assembly.GetManifestResourceStream("Slides.Core.js")!;
                using var reader = new StreamReader(stream);
                _engine = new Engine(options => options.TimeoutInterval(TimeSpan.FromSeconds(15))).Execute(reader.ReadToEnd());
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
}
