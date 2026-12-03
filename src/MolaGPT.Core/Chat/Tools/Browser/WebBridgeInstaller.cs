using System.Security.Cryptography;
using MolaGPT.Core.Net;

namespace MolaGPT.Core.Chat.Tools.Browser;

/// <summary>
/// Installs Kimi's local bridge service: one pinned release of
/// <c>kimi-webbridge.exe</c>, put where Kimi's own installer puts it, then started.
///
/// Kimi's documented path is <c>irm …/install.ps1 | iex</c>, a script fetched
/// fresh on every run and evaluated as is. The binary it downloads is unsigned
/// and no checksum is published, so nothing on Kimi's side ties either one to a
/// known build. What the script does is small (download the exe, run
/// <c>start</c>), so it is done here instead, against a version and digest
/// recorded when that release was looked at. Moving to a newer release means
/// updating both.
/// </summary>
public static class WebBridgeInstaller
{
    public const string Version = "v2.0.39";
    private const string Sha256 = "64a748589ba998332dd8a0a99b2d1750410865eb29208b4275593d7b71d56953";
    private const long MaxBytes = 64L * 1024 * 1024;

    private static readonly Uri BinaryUrl =
        new($"https://cdn.kimi.com/webbridge/{Version}/releases/kimi-webbridge-windows-amd64.exe");

    /// <summary>The command as Kimi documents it, for a user who wants to run it themselves.</summary>
    public const string DisplayCommand = "irm https://cdn.kimi.com/webbridge/install.ps1 | iex";

    /// <summary>
    /// Downloads and verifies the binary, then starts it. Success means the
    /// verified binary is in place; a daemon that does not start is reported by
    /// the status check that follows, as it was with Kimi's script.
    /// </summary>
    public static async Task<WebBridgeInstallResult> RunAsync(
        IProgress<string>? progress,
        CancellationToken ct)
    {
        var destination = WebBridgeAddress.DaemonInstallPath;
        if (destination is null)
            return new WebBridgeInstallResult(false, "无法确定用户目录。");

        var temp = destination + ".download";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            progress?.Report($"正在下载 kimi-webbridge {Version}…");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using (var response = await PublicHttp.GetAsync(BinaryUrl, null, timeout.Token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                if (!await DownloadVerifiedAsync(response.Content, temp, timeout.Token).ConfigureAwait(false))
                    return new WebBridgeInstallResult(false, "下载的文件校验失败，已放弃安装。");
            }

            File.Move(temp, destination, overwrite: true);
            progress?.Report("正在启动本地服务…");
            await WebBridgeClient.TryStartInstalledDaemonAsync(ct).ConfigureAwait(false);
            return new WebBridgeInstallResult(true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WebBridgeInstallResult(false, "配置超时。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new WebBridgeInstallResult(false, ex.Message);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<bool> DownloadVerifiedAsync(HttpContent content, string path, CancellationToken ct)
    {
        if (content.Headers.ContentLength > MaxBytes) return false;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var body = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxBytes) return false;
            hash.AppendData(buffer, 0, read);
            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        return string.Equals(Convert.ToHexString(hash.GetHashAndReset()), Sha256, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record WebBridgeInstallResult(bool Success, string? Error = null);
