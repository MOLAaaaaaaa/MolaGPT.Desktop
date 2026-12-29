using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MolaGPT.App.Rendering;
using MolaGPT.Core.Chat.Agents.External;
using MolaGPT.Core.Chat.Tools.PythonExecution;
using MolaGPT.Core.Models;
using MolaGPT.Storage;

namespace MolaGPT.App.Remote;

/// <summary>The files a reply hands over: a phone sees their names and reads them in pieces.</summary>
public sealed partial class RemoteControlHost
{
    private const int FileChunkBytes = 256 * 1024;

    /// <summary>Path by id, for the files on messages sent to a phone. It can read nothing else.</summary>
    private readonly ConcurrentDictionary<string, (string Conversation, string Path)> _files = new(StringComparer.Ordinal);

    /// <summary>Turns stored rows of one conversation into what a phone receives.</summary>
    private sealed class MessageProjector(RemoteControlHost host, string conversationId, Func<IReadOnlyList<MessageRow>> rows)
    {
        private readonly Func<string, string?>? _taskState = host.TaskStates(conversationId);
        private string[]? _roots;
        private HashSet<string>? _created;

        public JsonObject Message(MessageRow row, RemoteProjection.Detail detail = RemoteProjection.Detail.Normal)
        {
            var message = RemoteProjection.Message(row, detail, _taskState);
            if (Files(row) is { Count: > 0 } files) message["files"] = files;
            if (Text(message, "kind") == "task_notification" && ViewModels.TaskNotice.TryParse(row.Content) is { Count: 1 } notice
                && host.DispatchRows(conversationId, "references", ids: [notice.Id]).FirstOrDefault() is { } task)
                message["taskTitle"] = task.Title;
            return message;
        }

        private JsonArray? Files(MessageRow row)
        {
            if (row.Role != ChatMessage.RoleAssistant) return null;
            var tools = Tools(row, AgentTools.Edit, PythonExecutionTool.ToolName);
            if (tools.Count == 0 && !row.Content.Contains("](")) return null;
            if (JsonNode.Parse(row.Meta ?? "{}")?["streaming"] is not null) return null;

            var edits = Edits(tools).Select(OutputPath).OfType<string>().ToArray();
            if (edits.Length > 0)
            {
                // A file the agent only edited belongs to the project, as on the desktop.
                _created ??= rows().Where(r => r.Role == ChatMessage.RoleAssistant).SelectMany(r => Edits(Tools(r, AgentTools.Edit)))
                    .Where(c => c.Kind == AgentFileChangeKind.Add).Select(c => OutputPath(c)!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                edits = edits.Where(_created.Contains).ToArray();
            }
            var results = tools.Where(t => Text(t, "name") == PythonExecutionTool.ToolName)
                .Select(t => Text(t, "result_preview_json")).OfType<string>().ToArray();
            if (_roots is null)
            {
                var stored = host._conversations.Get(conversationId);
                var project = host._chat.Projects?.Find(stored?.ProjectId);
                IReadOnlyList<string> folders = stored?.WorkDir is { } dir && dir != project?.Path ? [dir] : project?.Folders ?? [];
                _roots = [.. folders, PythonExecutionTool.GetSessionDirectory(conversationId)];
            }

            return new JsonArray(DeliverableFiles.Resolve(row.Content, edits, results, _roots).Select(file =>
            {
                var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(conversationId + "\n" + file.FullPath)))[..32];
                host._files[id] = (conversationId, file.FullPath);
                return (JsonNode)new JsonObject
                {
                    ["id"] = id,
                    ["name"] = file.Name,
                    ["label"] = DeliverableFiles.Label(file.Name),
                    ["size"] = file.Bytes
                };
            }).ToArray());
        }

        private static string? OutputPath(AgentFileChange change) =>
            change.Kind == AgentFileChangeKind.Delete ? null : change.MovedTo ?? change.Path;

        private static IEnumerable<AgentFileChange> Edits(IEnumerable<JsonObject> tools) =>
            tools.Where(t => Text(t, "name") == AgentTools.Edit && Text(t, "status") == "completed")
                .SelectMany(t => AgentFileChange.FromArguments(Text(t, "arguments_json")));

        private static List<JsonObject> Tools(MessageRow row, params string[] names) =>
            row.Meta is { } meta && names.Any(name => meta.Contains(name, StringComparison.Ordinal))
            && JsonNode.Parse(meta)?["tool_calls"] is JsonArray tools
                ? tools.OfType<JsonObject>().Where(t => names.Contains(Text(t, "name"))).ToList()
                : [];
    }

    private async Task<JsonObject> FileAsync(JsonObject args)
    {
        if (!_files.TryGetValue(Text(args, "fileId") ?? string.Empty, out var file))
            throw new RemoteError("not_found", "文件不可用，请重新打开对话");
        if (!AllowedConversation(file.Conversation)) throw AccessDenied();
        var path = file.Path;
        var offset = Long(args, "offset") ?? 0;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxUploadBytes)
                throw new RemoteError("too_large", $"文件超过 {MaxUploadBytes / 1024 / 1024} MB，请在电脑上打开");
            var version = $"{stream.Length}-{File.GetLastWriteTimeUtc(path).Ticks}";
            if (offset < 0 || offset > stream.Length || offset > 0 && Text(args, "version") != version)
                throw new RemoteError("changed", "文件内容已变更，请重新下载");
            stream.Position = offset;
            var chunk = new byte[Math.Min(FileChunkBytes, stream.Length - offset)];
            await stream.ReadExactlyAsync(chunk).ConfigureAwait(false);
            return new JsonObject { ["size"] = stream.Length, ["version"] = version, ["data"] = Convert.ToBase64String(chunk) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RemoteError("not_found", "无法读取文件，可能已移动、删除或被占用");
        }
    }
}
