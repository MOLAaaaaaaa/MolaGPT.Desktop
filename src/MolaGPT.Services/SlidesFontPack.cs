using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace MolaGPT.Desktop.Services;

/// <summary>
/// Fonts the slides layout was measured with, downloaded per family the first time a page needs them.
/// The embedded manifest pins every file's size and SHA-256.
/// </summary>
public sealed class SlidesFontPack
{
    public const string NotificationKey = "slides-fonts";
    private const string BaseUrl = "https://chatgpt.wljay.cn/v2/fonts/slides-desktop/";

    public sealed record Face(string Family, bool Bold, string File, long Bytes, string Sha256);

    private readonly HttpClient _http;
    private readonly NotificationCenter _notifications;
    private readonly SemaphoreSlim _download = new(1, 1);
    private readonly string _version;
    private readonly Face[] _faces;

    public SlidesFontPack(HttpClient http, NotificationCenter notifications, string? root = null)
    {
        _http = http;
        _notifications = notifications;
        Root = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MolaGPT", "slides-fonts");
        using var stream = typeof(SlidesFontPack).Assembly.GetManifestResourceStream("Slides.Fonts.json")!;
        var manifest = JsonNode.Parse(stream)!;
        _version = (string)manifest["version"]!;
        _faces = manifest["files"]!.AsArray().Select(f => new Face(
            (string)f!["family"]!, (bool)f["bold"]!, (string)f["file"]!, (long)f["bytes"]!, (string)f["sha256"]!)).ToArray();
    }

    public string Root { get; }

    /// <summary>Bytes downloaded and total while fonts are being prepared; raised once more with done == total at the end.</summary>
    public event Action<long, long>? DownloadProgress;
    private string Folder => Path.Combine(Root, _version);

    public bool Knows(string family) => _faces.Any(f => f.Family == family);

    /// <summary>Path of a downloaded face, or null when it is not on disk yet.</summary>
    public string? PathFor(string family, bool bold)
    {
        var face = _faces.FirstOrDefault(f => f.Family == family && f.Bold == bold);
        if (face is null) return null;
        var path = Path.Combine(Folder, face.File);
        return File.Exists(path) ? path : null;
    }

    /// <summary>Downloaded faces, for pages that load the fonts themselves.</summary>
    public IEnumerable<(Face Face, string Path)> Available() =>
        _faces.Select(f => (f, Path.Combine(Folder, f.File))).Where(f => File.Exists(f.Item2));

    /// <summary>Downloads both weights of every listed family that is not on disk yet.</summary>
    public async Task EnsureAsync(IEnumerable<string> families, CancellationToken ct)
    {
        var wanted = families.ToHashSet(StringComparer.Ordinal);
        if (Missing(wanted).Length == 0) return;
        await _download.WaitAsync(ct);
        try
        {
            var missing = Missing(wanted);
            if (missing.Length > 0) await DownloadAsync(missing, ct);
        }
        finally
        {
            _download.Release();
        }
    }

    private Face[] Missing(HashSet<string> families) =>
        _faces.Where(f => families.Contains(f.Family) && !File.Exists(Path.Combine(Folder, f.File))).ToArray();

    private async Task DownloadAsync(Face[] faces, CancellationToken ct)
    {
        var total = faces.Sum(f => f.Bytes);
        long done = 0;
        void Report()
        {
            _notifications.Progress(NotificationKey, "正在准备演示文稿资源",
                $"{Megabytes(done)} / {Megabytes(total)} MB", (double)done / total);
            DownloadProgress?.Invoke(done, total);
        }
        Report();
        try
        {
            Directory.CreateDirectory(Folder);
            foreach (var face in faces)
            {
                var target = Path.Combine(Folder, face.File);
                var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using var response = await _http.GetAsync(BaseUrl + _version + "/" + face.File,
                        HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!response.IsSuccessStatusCode)
                        throw new HttpRequestException($"服务器暂时不可用（{(int)response.StatusCode}）", null, response.StatusCode);
                    await using (var source = await response.Content.ReadAsStreamAsync(ct))
                    await using (var file = File.Create(temp))
                    {
                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buffer = new byte[81920];
                        long read = 0, lastReport = Environment.TickCount64;
                        int n;
                        while ((n = await source.ReadAsync(buffer, ct)) > 0)
                        {
                            read += n;
                            if (read > face.Bytes) throw new InvalidDataException("字体文件大小不符");
                            hash.AppendData(buffer, 0, n);
                            await file.WriteAsync(buffer.AsMemory(0, n), ct);
                            done += n;
                            if (Environment.TickCount64 - lastReport >= 200)
                            {
                                lastReport = Environment.TickCount64;
                                Report();
                            }
                        }
                        if (read != face.Bytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != face.Sha256)
                            throw new InvalidDataException("字体文件校验失败");
                    }
                    File.Move(temp, target, true);
                }
                finally
                {
                    File.Delete(temp);
                }
            }
            foreach (var old in Directory.EnumerateDirectories(Root).Where(d => Path.GetFileName(d) != _version))
                Directory.Delete(old, true);
            _notifications.Success("演示文稿资源已就绪", key: NotificationKey);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _notifications.Dismiss(NotificationKey);
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            DiagnosticLog.WriteFailure("slides", "font_download", ex);
            _notifications.Error("演示文稿资源下载失败", "无法连接 MolaGPT", NotificationKey);
            throw new HttpRequestException("无法连接 MolaGPT", ex);
        }
        catch (Exception ex)
        {
            DiagnosticLog.WriteFailure("slides", "font_download", ex);
            _notifications.Error("演示文稿资源下载失败", ex.Message, NotificationKey);
            throw;
        }
        finally
        {
            DownloadProgress?.Invoke(total, total);
        }
    }

    public void Delete()
    {
        if (!_download.Wait(0)) throw new InvalidOperationException("演示文稿资源正在下载，请稍后再试");
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
        finally
        {
            _download.Release();
        }
    }

    private static string Megabytes(long bytes) =>
        (bytes / 1048576d).ToString("0.0", CultureInfo.InvariantCulture);
}
