using System.Diagnostics;
using Avalonia.Controls;
using MolaGPT.Core.Chat.Tools;
using MolaGPT.Core.Chat.Tools.PythonExecution;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Rendering;

// Web links may use the shell. Model-supplied local paths must never be executed.
internal static class LinkLauncher
{
    // Citation pills and cards only accept web URLs.
    public static bool CanOpen(string? url) => Parse(url) is not null;

    public static void Open(string? url)
    {
        if (Parse(url) is not { } uri) return;

        try
        {
            Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true });
        }
        catch
        {
            // No default browser, or the shell refused; not worth a dialog.
        }
    }

    internal static bool IsLocalLink(string? url) =>
        url is { Length: > 2 } && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.IsFile && uri.Host.Length == 0 && !uri.IsUnc;

    internal static string? ResolveFile(string url, IReadOnlyList<string> roots)
    {
        if (!IsLocalLink(url)) return null;
        var local = new Uri(url).LocalPath;
        foreach (var candidate in new[] { local, Uri.UnescapeDataString(local) })
        {
            var path = candidate.Split('#', 2)[0];
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//")
                || path.AsSpan(2).Contains(':') || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0
                || !roots.Any(root => WorkspaceScope.Covers(root, path))) continue;
            if (WorkspaceScope.ResolveLinks(path) is { } target
                && roots.Any(root => WorkspaceScope.Covers(root, target)) && File.Exists(target))
                return target;
        }
        return null;
    }

    public static async Task OpenMarkdownAsync(Control source, string url)
    {
        if (CanOpen(url)) { Open(url); return; }
        if (TopLevel.GetTopLevel(source) is not Views.MainWindow { DataContext: MainViewModel main } owner
            || !main.Chat.IsWork || main.Chat.ConversationId is not { } id) return;

        string[] roots = [.. main.Chat.ActiveProject?.Folders ?? [], PythonExecutionTool.GetSessionDirectory(id)];
        try
        {
            var file = await Task.Run(() => ResolveFile(url, roots));
            if (main.Chat.ConversationId != id) return;
            if (file is null)
            {
                owner.NotificationCenter.Warning("无法打开文件", "文件不存在或不在当前工作区内。", key: "workspace-link");
                return;
            }
            var extension = Path.GetExtension(file).ToLowerInvariant();
            if (extension is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".bmp")
            {
                await Views.ImagePreviewWindow.ShowAsync(owner, file, Path.GetFileName(file), projectFolders: roots);
                return;
            }
            // Use a known viewer for text. Only reveal archives and other file types.
            var start = extension is ".md" or ".txt" or ".markdown"
                ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe")) { ArgumentList = { file } }
                : new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                    { Arguments = $"/select,\"{file}\"" };
            Process.Start(start)?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            owner.NotificationCenter.Warning("无法打开文件", ex.Message, key: "workspace-link");
        }
    }

    private static Uri? Parse(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? uri
            : null;
}
