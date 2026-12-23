using System.Text;
using MolaGPT.Core.Chat.Tools;

namespace MolaGPT.Core.Chat;

/// <summary>
/// A project's own instructions: <c>AGENTS.md</c> in the root of its folder, the file
/// other agents read as well. Only that one file, never those of parent folders.
/// </summary>
public static class ProjectInstructions
{
    public const string FileName = "AGENTS.md";

    /// <summary>What goes into every request; the rest the model can read itself.</summary>
    public const int PromptByteLimit = 32 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>The instructions as sent with a request, or null when there are none.</summary>
    public static string? ForPrompt(string folder)
    {
        if (Locate(folder) is not { } path || !File.Exists(path)) return null;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[PromptByteLimit + 1];
        var length = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        var truncated = length > PromptByteLimit;
        if (truncated)
        {
            length = PromptByteLimit;
            while (length > 0 && (bytes[length] & 0xC0) == 0x80) length--; // Not inside a character.
        }

        var text = Encoding.UTF8.GetString(bytes, 0, length).TrimStart('\uFEFF').Trim();
        if (text.Length == 0) return null;
        return truncated ? text + $"\n\n（{FileName} 较长，以上是前 32 KB，其余内容需要时再读取该文件）" : text;
    }

    /// <summary>The whole file for editing; empty when there is none.</summary>
    public static string Load(string folder)
    {
        var path = Locate(folder) ?? throw new IOException($"{FileName} 指向项目文件夹之外，不能在这里编辑。");
        if (!File.Exists(path)) return string.Empty;
        try { return StrictUtf8.GetString(File.ReadAllBytes(path)).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { throw new IOException($"{FileName} 不是 UTF-8 编码，不能在这里编辑。"); }
    }

    /// <summary>Writes the file with the line endings and byte order mark it had.
    /// Nothing is created for empty instructions.</summary>
    public static void Save(string folder, string text)
    {
        var before = Load(folder);
        var path = Locate(folder)!;
        var exists = File.Exists(path);
        if (!exists && string.IsNullOrWhiteSpace(text)) return;

        var hasMark = exists && File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble);
        File.WriteAllText(path, text.ReplaceLineEndings(before.Contains("\r\n") ? "\r\n" : "\n"), new UTF8Encoding(hasMark));
    }

    /// <summary>A link may lead anywhere, and what it leads to would be sent to the
    /// model unasked, so one that leaves the project does not count.</summary>
    private static string? Locate(string folder)
    {
        var path = WorkspaceScope.ResolveLinks(Path.Combine(folder, FileName));
        return WorkspaceScope.Covers(folder, path) ? path : null;
    }
}
