using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MolaGPT.Core.Chat.Tools.PythonExecution;
using MolaGPT.Desktop.Services;
using MolaGPT.Presentation;
using MolaGPT.Presentation.Artifacts;
using MolaGPT.ViewModels;

namespace MolaGPT.App.Rendering;

public sealed record DeliveryCard(ActionRow Owner, string Name, ArtifactItemViewModel? Item = null,
    string? Ticket = null, Uri? Download = null)
{
    private static readonly HttpClient PublicFiles = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private ArtifactItemViewModel? _downloaded;

    public async Task<ArtifactItemViewModel?> GetFileAsync(ChatViewModel chat, Window window)
    {
        var existing = _downloaded ?? Item;
        if (existing != null)
        {
            if (!File.Exists(existing.FullPath)) throw new FileNotFoundException("文件已移动或删除。");
            return chat.Artifacts.FirstOrDefault(i => i.Id == existing.Id);
        }

        // Keep the server-supplied filename out of the local filesystem.
        var path = Path.GetTempFileName();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await using (var stream = File.OpenWrite(path))
            {
                if (Download != null)
                {
                    using var response = await PublicFiles.GetAsync(Download, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    response.EnsureSuccessStatusCode();
                    await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                    var buffer = new byte[81920];
                    int count;
                    while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
                    {
                        if (stream.Length + count > 200L * 1024 * 1024)
                            throw new IOException("文件超过 200 MB，请使用正文链接下载。");
                        await stream.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                    }
                }
                else
                {
                    var actions = (ServerToolActions)Application.Current!.Resources["ServerToolActions"]!;
                    await actions.DownloadAsync(Ticket!, stream, timeout.Token);
                }
            }
            if (!chat.Messages.Contains(Owner.Message) || !Owner.Deliverables.Contains(this) || !window.IsVisible) return null;
            var file = new FileInfo(path);
            _downloaded = new ArtifactItemViewModel(new(Name, Name, path, file.Length, file.LastWriteTimeUtc,
                Kind == ArtifactRenderKind.Image)) { IsTemporaryPreview = true };
            window.Closed += (_, _) => DeletePreview(path);
            chat.ArtifactWorkspace.SetOutputs(Owner.Message, Owner.Deliverables
                .Select(c => c.Item ?? c._downloaded).OfType<ArtifactItemViewModel>().ToArray());
            return _downloaded;
        }
        finally { if (_downloaded == null) DeletePreview(path); }
    }

    private static void DeletePreview(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    private ArtifactRenderKind Kind => FenceArtifactCapture.MapExtension(Path.GetExtension(Name));
    public bool Table => Kind == ArtifactRenderKind.Table;
    public bool Image => Kind is ArtifactRenderKind.Image or ArtifactRenderKind.Svg;
    public string Icon => Table ? "\uE80A" : Image ? "\uEB9F" : "\uE8A5";
    public string Description
    {
        get
        {
            var label = DeliverableFiles.Label(Name);
            return Item?.Bytes is { } size ? $"{label} · {ArtifactItemViewModel.FormatSize(size)}" : label;
        }
    }
}

public sealed partial class ActionRow
{
    public ObservableCollection<DeliveryCard> Deliverables { get; } = [];
    private string? _loadedContent;

    /// <summary>Canvas fences are not listed: each already has its card where the answer put it.</summary>
    internal async void LoadDeliverables(ChatViewModel chat, IEnumerable<MarkupUnitBlock> tools, Func<bool> current)
    {
        var content = Message.Content;
        if (_loadedContent == content) return;
        _loadedContent = content;
        var workspace = chat.ArtifactWorkspace;
        var cards = new List<DeliveryCard>();
        foreach (var block in tools)
            if (block.Unit is { FileTicket: { } ticket, Filename: { Length: > 0 } filename })
                cards.Add(new(this, Path.GetFileName(filename), Ticket: ticket));

        var files = new List<ArtifactItemViewModel>();
        if (content.Contains("/v2/api/sandbox_files/", StringComparison.Ordinal))
        {
            foreach (var link in Markdig.Markdown.Parse(content).Descendants<LinkInline>())
            {
                if (link.IsImage || !Uri.TryCreate(link.Url, UriKind.Absolute, out var uri)
                    || uri is not { Scheme: "https", Host: "chatgpt.wljay.cn", IsDefaultPort: true, UserInfo: "" }
                    || !uri.AbsolutePath.StartsWith("/v2/api/sandbox_files/", StringComparison.Ordinal)
                    || uri.Segments.Length != 5) continue;
                var name = Uri.UnescapeDataString(uri.Segments[^1]);
                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) continue;
                name = Regex.Replace(name, @"^.*?_\d{10}_[a-f0-9]{13}_", "");
                if (Path.HasExtension(name)) cards.Add(new(this, name, Download: uri));
            }
        }
        // History is materialized just before the conversation's provider is restored.
        if (chat.IsConversationLoading)
        {
            await Task.Yield();
            if (!current() || _loadedContent != content) return;
        }
        if (chat.IsWork && chat.ConversationId is { } id)
        {
            var edits = CreatedFiles(chat);
            var results = Message.ToolCalls.Where(t => t.Name == PythonExecutionTool.ToolName)
                .Select(t => t.ResultPreviewJson).OfType<string>().ToArray();
            if (edits.Length > 0 || results.Length > 0 || content.Contains("]("))
            {
                string[] roots = [.. chat.ActiveProject?.Folders ?? [], PythonExecutionTool.GetSessionDirectory(id)];
                var outputs = await Task.Run(() => DeliverableFiles.Resolve(content, edits, results, roots));
                if (!current() || _loadedContent != content || chat.ConversationId != id) return;
                foreach (var file in outputs)
                {
                    var item = workspace.ResolveOutput(file);
                    files.Add(item);
                    cards.Add(new(this, item.FileName, item));
                }
            }
        }
        workspace.SetOutputs(Message, files);
        Deliverables.Clear();
        foreach (var card in cards.DistinctBy(c => c.Ticket ?? c.Download?.AbsoluteUri ?? c.Item!.Id))
            Deliverables.Add(card);
    }

    // A file the agent only edited belongs to the project; one it created in this
    // conversation stays a deliverable through later revisions.
    private string[] CreatedFiles(ChatViewModel chat)
    {
        var edits = Edits(Message).Select(f => f.OutputPath).OfType<string>().ToArray();
        if (edits.Length == 0) return edits;
        var created = chat.Messages.SelectMany(Edits).Where(f => f.IsNew).Select(f => f.OutputPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. edits.Where(created.Contains)];

        static IEnumerable<AgentFileChangeViewModel> Edits(MessageViewModel message) =>
            message.ToolCalls.Where(t => t.IsCompleted).SelectMany(t => t.FileChanges);
    }
}
