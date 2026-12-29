using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MolaGPT.Core.Chat.Agents.External;

public enum AgentFileChangeKind
{
    Update,
    Add,
    Delete
}

/// <summary>
/// One file an agent changes. <see cref="Diff"/> is unified-diff text: hunk headers
/// (<c>@@</c>) and lines prefixed with a space, <c>+</c> or <c>-</c>, without the
/// <c>---</c>/<c>+++</c> file header.
/// </summary>
public sealed record AgentFileChange(string Path, AgentFileChangeKind Kind, string Diff, string? MovedTo = null)
{
    /// <summary>Beyond this a diff is cut: it is stored with the message and nobody
    /// reads further in a chat row.</summary>
    private const int MaxDiffChars = 60_000;
    private const string CutMark = "@@ 其余改动未显示 @@";

    public int Added => CountLines('+');
    public int Removed => CountLines('-');
    /// <summary>The counts cover only the part of the diff that was kept.</summary>
    public bool IsCut => Diff.EndsWith(CutMark, StringComparison.Ordinal);

    private int CountLines(char mark)
    {
        var count = 0;
        var start = true;
        foreach (var ch in Diff)
        {
            if (start && ch == mark) count++;
            start = ch == '\n';
        }
        return count;
    }

    public static AgentFileChange Create(string path, AgentFileChangeKind kind, string diff, string? movedTo = null) =>
        new(path, kind, diff.Length <= MaxDiffChars
            ? diff
            : diff[..(diff.LastIndexOf('\n', MaxDiffChars - 1) + 1)] + CutMark, movedTo);

    /// <summary>A whole file written or removed, as a diff.</summary>
    public static AgentFileChange Whole(string path, AgentFileChangeKind kind, string content) =>
        Create(path, kind, Prefix(content, kind == AgentFileChangeKind.Delete ? '-' : '+'));

    /// <summary>One passage replaced by another.</summary>
    public static AgentFileChange Replace(string path, IEnumerable<(string Old, string New)> edits) =>
        Create(path, AgentFileChangeKind.Update, string.Join("@@\n", edits.Select(e => Hunk(e.Old, e.New))));

    private static string Hunk(string before, string after)
    {
        var old = Lines(before);
        var now = Lines(after);
        var head = 0;
        while (head < old.Length && head < now.Length && old[head] == now[head]) head++;
        var tail = 0;
        while (tail < old.Length - head && tail < now.Length - head && old[^(tail + 1)] == now[^(tail + 1)]) tail++;

        var text = new StringBuilder();
        foreach (var line in old[..head]) text.Append(' ').Append(line).Append('\n');
        foreach (var line in old[head..^tail]) text.Append('-').Append(line).Append('\n');
        foreach (var line in now[head..^tail]) text.Append('+').Append(line).Append('\n');
        foreach (var line in old[^tail..]) text.Append(' ').Append(line).Append('\n');
        return text.ToString();
    }

    private static string Prefix(string content, char mark)
    {
        var text = new StringBuilder();
        foreach (var line in Lines(content)) text.Append(mark).Append(line).Append('\n');
        return text.ToString();
    }

    private static string[] Lines(string text)
    {
        if (text.Length == 0) return [];
        var lines = text.Replace("\r\n", "\n").Split('\n');
        return lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>A path inside the project as the project knows it.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(path))]
    public static string? Relative(string? path, string? folder)
    {
        if (string.IsNullOrEmpty(folder) || !System.IO.Path.IsPathFullyQualified(path ?? string.Empty)) return path;
        var relative = System.IO.Path.GetRelativePath(folder, path!);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative;
    }

    /// <summary>The arguments of an <see cref="AgentTools.Edit"/> row.</summary>
    public static string ToArguments(IEnumerable<AgentFileChange> changes, string? folder) => new JsonObject
    {
        ["files"] = new JsonArray(changes.Select(c => (JsonNode)new JsonObject
        {
            ["path"] = Relative(c.Path, folder),
            ["kind"] = c.Kind.ToString().ToLowerInvariant(),
            ["diff"] = c.Diff,
            ["moved_to"] = Relative(c.MovedTo, folder)
        }).ToArray())
    }.ToJsonString(AgentTools.Json);

    public static IReadOnlyList<AgentFileChange> FromArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return [];
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.Array("files") is not { } files) return [];
            return files.EnumerateArray()
                .Where(f => f.Str("path") is not null)
                .Select(f => new AgentFileChange(
                    f.Str("path")!,
                    Enum.TryParse<AgentFileChangeKind>(f.Str("kind"), ignoreCase: true, out var kind) ? kind : AgentFileChangeKind.Update,
                    f.Str("diff") ?? string.Empty,
                    f.Str("moved_to")))
                .ToArray();
        }
        catch (JsonException) { return []; }
    }
}
