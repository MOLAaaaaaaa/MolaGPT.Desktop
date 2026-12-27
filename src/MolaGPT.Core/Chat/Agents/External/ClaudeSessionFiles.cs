using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Models;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>
/// The session files Claude Code keeps, one per session, in a folder named after the
/// working directory.
/// </summary>
internal static partial class ClaudeSessionFiles
{
    private const int HeadBytes = 64 * 1024;
    private const int TitleLength = 120;

    public static string ConfigFolder =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    public static IReadOnlyList<ExternalAgentProject> ListProjects()
    {
        var home = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 }
            ? ConfigFolder : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var file = Path.Combine(home, ".claude.json");
        if (!File.Exists(file)) return [];
        using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
        if (doc.RootElement.Obj("projects") is not { } projects) return [];

        var result = new List<ExternalAgentProject>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var project in projects.EnumerateObject())
        {
            if (!Path.IsPathFullyQualified(project.Name)) continue;
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Name));
            if (!seen.Add(path) || !Directory.Exists(path)) continue;
            result.Add(new(new DirectoryInfo(path).Name, path, ExternalAgents.ClaudeCodeProviderId));
        }
        return result;
    }

    public static string FolderFor(string configFolder, string workingDirectory) =>
        Path.Combine(configFolder, "projects", NotAlphanumeric().Replace(Path.TrimEndingDirectorySeparator(workingDirectory), "-"));

    [GeneratedRegex("[^a-zA-Z0-9]")]
    private static partial Regex NotAlphanumeric();

    [GeneratedRegex(@"\[Image #\d+\]")]
    private static partial Regex ImageMark();

    // Claude Code registers each live session in sessions/<pid>.json. A crash
    // can leave a registration behind, so check the process too.
    private static HashSet<string> LiveSessions(string configFolder)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var directory = Path.Combine(configFolder, "sessions");
        if (!Directory.Exists(directory)) return result;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file), out var pid) || pid <= 0) continue;
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) continue;
                // Claude can rewrite a registration in place, leaving trailing bytes.
                var reader = new Utf8JsonReader(File.ReadAllBytes(file));
                using var entry = JsonDocument.ParseValue(ref reader);
                if (entry.RootElement.Str("sessionId") is { } id) result.Add(id);
            }
            catch (ArgumentException) { } // The process has already exited.
            catch (FileNotFoundException) { } // Removed during enumeration.
            catch (JsonException) { } // Registration is still being written.
        }
        return result;
    }

    public static void CheckAvailable(string configFolder, string sessionId)
    {
        if (LiveSessions(configFolder).Contains(sessionId))
            throw new ExternalAgentException("该会话正在使用中，请先关闭原会话。");
    }

    /// <summary>Sessions a person started in this folder, newest first.</summary>
    public static IReadOnlyList<ExternalAgentSession> List(string configFolder, string workingDirectory)
    {
        var folder = new DirectoryInfo(FolderFor(configFolder, workingDirectory));
        if (!folder.Exists) return [];
        var live = LiveSessions(configFolder);
        var oldest = ExternalAgentProvider.OldestSession.UtcDateTime;
        return folder.EnumerateFiles("*.jsonl")
            .Where(f => f.LastWriteTimeUtc >= oldest && !live.Contains(Path.GetFileNameWithoutExtension(f.Name)))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => ReadTitle(f, workingDirectory) is { } title
                ? new ExternalAgentSession(ExternalAgentKind.ClaudeCode, Path.GetFileNameWithoutExtension(f.Name), title, f.LastWriteTimeUtc)
                : null)
            .OfType<ExternalAgentSession>()
            .ToArray();
    }

    // Claude encodes different non-ASCII folder names as the same run of dashes.
    // Older transcripts may not include a working directory.
    private static bool MatchesFolder(JsonElement entry, string folder)
    {
        if (entry.Str("cwd") is not { Length: > 0 } cwd) return !folder.Any(c => !char.IsAscii(c));
        return Path.IsPathFullyQualified(cwd) &&
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string? ReadTitle(FileInfo file, string workingDirectory)
    {
        string? named = null, summary = null, said = null;
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        // Always finish a JSONL record. An image can take the first prompt well
        // past the title scan budget, even when its text is only a few words.
        var remaining = HeadBytes;
        while (remaining > 0 && reader.ReadLine() is { } line)
        {
            remaining -= Encoding.UTF8.GetByteCount(line) + 1;
            if (Parse(line) is not { } entry) continue;
            switch (entry.Str("type"))
            {
                case "custom-title":
                    named = entry.Str("customTitle") ?? named;
                    break;
                case "summary":
                    summary = entry.Str("summary") ?? summary;
                    break;
                case "user" when said is null && UserText(entry) is { } text:
                    // The first message decides: a session continued from MolaGPT is
                    // still the user's own.
                    if (!MatchesFolder(entry, workingDirectory)) return null;
                    if (entry.Str("entrypoint")?.StartsWith("sdk-", StringComparison.Ordinal) == true) return null;
                    said = text;
                    break;
            }
        }
        return said is null ? null : OneLine(named ?? summary ?? said);
    }

    private static JsonElement? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.Clone();
        }
        // The final record may still be in progress.
        catch (JsonException) { return null; }
    }

    public static string OneLine(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= TitleLength ? line : line[..TitleLength] + "…";
    }

    /// <summary>What the user typed in a user entry; null when the entry is a tool
    /// result, a subagent's prompt or text Claude Code put there itself.</summary>
    private static string? UserText(JsonElement entry, bool child = false)
    {
        if (entry.True("isMeta") || (!child && entry.True("isSidechain")) || entry.True("isCompactSummary")
            || entry.Obj("message") is not { } message) return null;
        var text = message.Str("content");
        if (text is null && message.Array("content") is { } blocks)
        {
            if (blocks.EnumerateArray().Any(b => b.Str("type") == "tool_result")) return null;
            text = string.Join('\n', blocks.EnumerateArray().Select(b => b.Str("text")).OfType<string>());
        }
        text = ImageMark().Replace(text ?? string.Empty, string.Empty).Trim();
        return text.Length == 0 || text.StartsWith('<') || text.StartsWith("[Request interrupted", StringComparison.Ordinal) ? null : text;
    }

    public static IReadOnlyList<ExternalAgentHistoryMessage> Read(string configFolder, string workingDirectory, string sessionId)
    {
        CheckAvailable(configFolder, sessionId);
        var path = Path.Combine(FolderFor(configFolder, workingDirectory), sessionId + ".jsonl");
        var history = ReadBranch(path, CancellationToken.None);
        var first = history.FirstOrDefault(entry => entry.Str("type") == "user" && UserText(entry) != null);
        if (first.ValueKind != JsonValueKind.Object || !MatchesFolder(first, workingDirectory))
            throw new ExternalAgentException("无法确认此会话属于当前项目。");
        return ToMessages(history, workingDirectory);
    }

    internal static string Transcript(string folder, string sessionId)
    {
        if (!Guid.TryParseExact(sessionId, "D", out _)) throw new ExternalAgentException("Claude Code 会话 ID 无效。");
        return Path.Combine(FolderFor(ConfigFolder, folder), sessionId + ".jsonl");
    }

    public static (string? SessionId, ClaudeFork? PendingFork) Fork(string folder, string sessionId,
        ClaudeFork? pending, IReadOnlyList<string> prompts, bool retry, CancellationToken ct)
    {
        if (retry && prompts.Count == 1) return (null, null);
        var path = Transcript(folder, sessionId);
        if (pending is not null && !File.Exists(path))
        {
            folder = pending.SourceDirectory;
            sessionId = pending.SessionId;
            path = Transcript(folder, sessionId);
        }
        else pending = null;

        var keep = prompts.Count - (retry ? 1 : 0);
        var matched = 0;
        string? boundary = null;
        foreach (var entry in ReadBranch(path, ct))
        {
            if (entry.Str("type") == "user" && UserText(entry) is { } text)
            {
                if (!retry && matched == keep) break;
                if (matched >= prompts.Count || (text != prompts[matched].Trim()
                    && !text.StartsWith(prompts[matched].TrimEnd() + "\n\nAttached files:", StringComparison.Ordinal)))
                    throw new ExternalAgentException("Claude Code 历史与当前对话不一致，无法定位分支。");
                matched++;
            }
            else if (matched == keep && entry.Str("type") == "assistant")
                boundary = entry.Str("uuid");
            if (pending is not null && entry.Str("uuid") == pending.MessageId) break;
        }
        if (matched < keep || boundary is null)
            throw new ExternalAgentException("找不到对应的 Claude Code 回答。");
        return (Guid.NewGuid().ToString(), new ClaudeFork(folder, sessionId, boundary));
    }

    // Claude writes child transcripts alongside the parent's jsonl, not in its message list.
    private static string ChildDirectory(string folder, string sessionId) =>
        Path.Combine(Path.GetDirectoryName(Transcript(folder, sessionId))!, sessionId, "subagents");

    private static bool IsChildId(string id) =>
        id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static JsonElement? ChildMeta(string path)
    {
        try { return Parse(File.ReadAllText(path)); }
        catch (FileNotFoundException) { return null; }
    }

    public static IReadOnlyList<JsonObject> ListChildren(string folder, string sessionId, CancellationToken ct)
    {
        var directory = ChildDirectory(folder, sessionId);
        if (!Directory.Exists(directory)) return [];
        var result = new List<JsonObject>();
        foreach (var path in Directory.EnumerateFiles(directory, "agent-*.meta.json"))
        {
            ct.ThrowIfCancellationRequested();
            var id = Path.GetFileName(path)["agent-".Length..^".meta.json".Length];
            if (!IsChildId(id) || ChildMeta(path) is not { } meta || meta.Long("spawnDepth") > 1) continue;
            result.Add(new JsonObject
            {
                ["id"] = id, ["label"] = meta.Str("description") ?? meta.Str("agentType") ?? "Claude Code",
                ["model"] = meta.Str("model"), ["status"] = meta.True("finished") ? "completed" : "history"
            });
        }
        return result;
    }

    public static (IReadOnlyList<ExternalAgentHistoryMessage> Messages, string? Status) ReadChild(
        string folder, string sessionId, string id, CancellationToken ct)
    {
        if (!IsChildId(id)) throw new ExternalAgentException("子代理标识无效。");
        var stem = Path.Combine(ChildDirectory(folder, sessionId), "agent-" + id);
        var meta = ChildMeta(stem + ".meta.json");
        if (meta?.Long("spawnDepth") > 1) throw new ExternalAgentException("找不到此对话的子代理。");
        if (!File.Exists(stem + ".jsonl")) return ([], null);
        using var file = new FileStream(stem + ".jsonl", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Encoding.UTF8);
        var entries = new List<JsonElement>();
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (Parse(line) is not { } entry || entry.Str("type") is not ("assistant" or "user")) continue;
            if (entry.Str("agentId") != id || entry.Str("sessionId") != sessionId || !entry.True("isSidechain"))
                throw new ExternalAgentException("子代理与当前对话不匹配。");
            entries.Add(entry);
        }
        var finished = meta?.True("finished") == true;
        return (ToMessages(entries, folder, child: true, running: !finished), finished ? "completed" : null);
    }

    private static IEnumerable<JsonElement> ReadBranch(string path, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var entries = new List<JsonElement>();
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (Parse(line) is { } entry && entry.Str("uuid") is not null && !entry.True("isSidechain"))
                entries.Add(entry);
        }
        return CurrentBranch(entries);
    }

    /// <summary>A rewound session keeps the abandoned branch in its file. Follow the
    /// parents back from the last message to get the one in use.</summary>
    private static IEnumerable<JsonElement> CurrentBranch(List<JsonElement> entries)
    {
        var byId = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var entry in entries) byId[entry.Str("uuid")!] = entry;

        var branch = new HashSet<string>(StringComparer.Ordinal);
        var last = entries.FindLastIndex(e => e.Str("type") is "user" or "assistant");
        var next = last < 0 ? null : entries[last].Str("uuid");
        while (next is not null && byId.TryGetValue(next, out var entry) && branch.Add(next))
            // Compaction starts a new chain and notes where the old one ended.
            next = entry.Str("parentUuid") ?? entry.Str("logicalParentUuid");

        // Results of calls made side by side hang off their own call, beside the chain.
        return entries.Where(e => branch.Contains(e.Str("uuid")!)
            || e.Str("sourceToolAssistantUUID") is { } call && branch.Contains(call));
    }

    private static List<ExternalAgentHistoryMessage> ToMessages(IEnumerable<JsonElement> entries, string folder, bool child = false, bool running = false)
    {
        var messages = new List<ExternalAgentHistoryMessage>();
        var text = new StringBuilder();
        var thinking = new StringBuilder();
        var tools = new List<ToolCallDelta>();
        DateTimeOffset? at = null;

        void EndReply()
        {
            if (text.Length > 0 || tools.Count > 0)
                messages.Add(new(ChatMessage.RoleAssistant, text.ToString(), thinking.Length == 0 ? null : thinking.ToString(),
                    tools.Select(t => !running && t.Status == "running" ? t with { Status = "cancelled" } : t).ToArray(), at));
            text.Clear();
            thinking.Clear();
            tools.Clear();
            at = null;
        }

        static void Append(StringBuilder target, string? part)
        {
            if (string.IsNullOrWhiteSpace(part)) return;
            if (target.Length > 0) target.Append("\n\n");
            target.Append(part);
        }

        foreach (var entry in entries)
        {
            var time = DateTimeOffset.TryParse(entry.Str("timestamp"), out var stamp) ? stamp : (DateTimeOffset?)null;
            if (entry.Str("type") == "user")
            {
                if (UserText(entry, child) is { } said)
                {
                    EndReply();
                    messages.Add(new(ChatMessage.RoleUser, said, null, [], time));
                    continue;
                }
                foreach (var block in entry.Obj("message")?.Array("content")?.EnumerateArray() ?? default)
                {
                    if (block.Str("type") != "tool_result") continue;
                    var index = tools.FindIndex(t => t.Id == block.Str("tool_use_id"));
                    if (index >= 0) tools[index] = ClaudeItems.Finish(tools[index], block, entry.Obj("toolUseResult") ?? default,
                        declined: entry.Str("toolDenialKind") is not null, folder);
                }
                continue;
            }
            if (entry.Str("type") != "assistant") continue;
            foreach (var block in entry.Obj("message")?.Array("content")?.EnumerateArray() ?? default)
            {
                at ??= time;
                switch (block.Str("type"))
                {
                    case "text": Append(text, block.Str("text")); break;
                    case "thinking": Append(thinking, block.Str("thinking")); break;
                    case "tool_use" when ToHistoryTool(block, folder) is { } tool: tools.Add(tool with { ContentOffset = text.Length }); break;
                }
            }
        }
        EndReply();
        return messages;
    }

    private static ToolCallDelta? ToHistoryTool(JsonElement block, string folder) => ClaudeItems.ToTool(block, folder)
        ?? (block.Str("name") == "AskUserQuestion" && block.Obj("input") is { } input
            ? new(block.Str("id")!, UserQuestionDefaults.ToolName, "running",
                ArgumentsJson: ExternalAgentRun.QuestionArguments(ClaudeItems.Questions(input)))
            : null);
}
