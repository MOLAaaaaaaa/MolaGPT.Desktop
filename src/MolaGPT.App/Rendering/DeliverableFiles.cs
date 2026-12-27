using System.Text.Json;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MolaGPT.Core.Chat.Tools.PythonExecution;
using MolaGPT.Presentation.Artifacts;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Rendering;

/// <summary>The files a reply hands over, for its cards here and on a phone.</summary>
internal static class DeliverableFiles
{
    // Only use evidence from this turn. A directory scan also contains uploads and earlier outputs.
    public static List<WorkspaceArtifact> Resolve(string content, string[] edits, string[] results, string[] roots)
    {
        var files = new Dictionary<string, WorkspaceArtifact>(StringComparer.OrdinalIgnoreCase);
        void Add(string? link, bool explicitOutput = false)
        {
            if (string.IsNullOrWhiteSpace(link) || link.StartsWith('#')) return;
            try
            {
                if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && !uri.IsFile) return;
                var path = Path.IsPathRooted(link) || uri != null ? link
                    : Path.Combine(roots[0], Uri.UnescapeDataString(link));
                if (LinkLauncher.ResolveFile(path, roots) is not { } target || files.ContainsKey(target)) return;
                var info = new FileInfo(target);
                var ext = info.Extension.ToLowerInvariant();
                var kind = FenceArtifactCapture.MapExtension(ext);
                if (!explicitOutput && kind == ArtifactRenderKind.Code &&
                    ext is not (".pdf" or ".docx" or ".pptx" or ".xlsx" or ".txt" or ".zip" or ".tsv")) return;
                if (info.Length > 200L * 1024 * 1024) return;
                var root = roots.First(r => MolaGPT.Core.Chat.Tools.WorkspaceScope.Covers(r, target));
                files[target] = new(info.Name, Path.GetRelativePath(root, target), target, info.Length,
                    info.LastWriteTimeUtc, kind == ArtifactRenderKind.Image);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or UriFormatException)
            {
                // Files can disappear between a tool run and reopening the conversation.
            }
        }
        if (content.Contains("]("))
            foreach (var link in Markdig.Markdown.Parse(content).Descendants<LinkInline>())
                if (!link.IsImage) Add(link.Url);
        foreach (var path in edits) Add(path);
        foreach (var json in results)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("artifacts", out var artifacts) || artifacts.ValueKind != JsonValueKind.Array) continue;
                foreach (var artifact in artifacts.EnumerateArray())
                    if (artifact.ValueKind == JsonValueKind.Object && artifact.TryGetProperty("path", out var path)
                        && path.ValueKind == JsonValueKind.String) Add(path.GetString(), true);
            }
            catch (JsonException) { /* Older tool previews may be truncated. */ }
        }
        return [.. files.Values];
    }

    public static string Label(string name)
    {
        var kind = FenceArtifactCapture.MapExtension(Path.GetExtension(name));
        if (kind != ArtifactRenderKind.Code) return FenceArtifactCapture.KindLabel(kind);
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".py" or ".pyw" => "Python 脚本",
            ".js" or ".mjs" or ".cjs" => "JavaScript 脚本",
            ".ts" => "TypeScript 脚本",
            ".ps1" => "PowerShell 脚本",
            ".sh" => "Shell 脚本",
            ".bat" or ".cmd" => "批处理脚本",
            ".doc" or ".docx" => "Word 文档",
            ".xls" or ".xlsx" or ".xlsm" => "Excel 工作簿",
            ".ppt" or ".pptx" => "PowerPoint 演示文稿",
            ".pdf" => "PDF 文档",
            ".txt" => "文本文档",
            ".tsv" => "TSV 表格",
            ".json" => "JSON 数据",
            ".xml" => "XML 文档",
            ".yaml" or ".yml" => "YAML 文件",
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => "压缩包",
            _ => "产物文件"
        };
    }
}
