using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MolaGPT.Core.Disk;

namespace MolaGPT.Desktop.Services;

/// <summary>
/// Manages the on-demand Cua Driver runtime for Computer Use: pinned version,
/// pinned SHA-256 verification, bounded zip extraction, pre-activation probe,
/// atomic switch, and clean removal.
/// </summary>
public sealed class ComputerUseRuntimeManager
{
    public const string PinnedVersion = "0.76.3";
    public const string PinnedArchitecture = "windows-x86_64";
    public const string ArchiveFileName = "cua-driver-rs-0.76.3-windows-x86_64.zip";
    public const string ExpectedSha256 = "736550bb9a846580e5767a11ba3f1cb71890a08e944b3ea32346bbb2d10e6382";
    public const long EstimatedDownloadBytes = 33_423_121L;
    public const long MaxDownloadBytes = 64L * 1024 * 1024;
    public const int MaxExtractEntries = 64;
    public const long MaxExtractBytes = 160L * 1024 * 1024;

    private const string OfficialDownloadUrl =
        "https://github.com/trycua/cua/releases/download/cua-driver-rs-v0.76.3/cua-driver-rs-0.76.3-windows-x86_64.zip";

    public const string DefaultDownloadUrl = "https://gh-proxy.com/" + OfficialDownloadUrl;

    private const string Label = "计算机使用驱动";
    private const string RuntimeDirectoryName = "runtimes";
    private const string InstalledMetadataFileName = "installed.json";
    private const string StampFileName = ".molagpt-computer-use.json";
    private const string DriverExeName = "cua-driver.exe";
    private const string UiaHelperExeName = "cua-driver-uia.exe";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly HttpClient _http;
    private readonly string _downloadUrl;
    private readonly string _baseDirectory;
    private readonly SemaphoreSlim _storageOperation = new(1, 1);

    public ComputerUseRuntimeManager(
        HttpClient http,
        string? downloadUrl = null,
        string? baseDirectory = null)
    {
        _http = http;
        _downloadUrl = string.IsNullOrWhiteSpace(downloadUrl) ? DefaultDownloadUrl : downloadUrl!.Trim();
        _baseDirectory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MolaGPT Desktop",
            "ComputerUse");
    }

    public static bool IsSupportedPlatform =>
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    public string BaseDirectory => _baseDirectory;
    public string RuntimeRootDirectory => Path.Combine(BaseDirectory, RuntimeDirectoryName);
    public string IsolatedHomeDirectory => Path.Combine(BaseDirectory, "home");
    private string ArchiveRootDirectory => Path.Combine(BaseDirectory, "archives");
    private string InstalledMetadataPath => Path.Combine(BaseDirectory, InstalledMetadataFileName);

    public InstalledComputerUseRuntime? GetInstalled()
    {
        try
        {
            if (File.Exists(InstalledMetadataPath))
            {
                var meta = JsonSerializer.Deserialize<InstalledMetadata>(File.ReadAllText(InstalledMetadataPath), JsonOptions);
                if (meta is { Version.Length: > 0, DirectoryName.Length: > 0 }
                    && string.Equals(meta.Architecture, PinnedArchitecture, StringComparison.OrdinalIgnoreCase))
                {
                    var dir = Path.Combine(RuntimeRootDirectory, SafeSegment(meta.DirectoryName));
                    if (TryReadRuntime(dir) is { } selected)
                        return selected;
                }
            }

            if (Directory.Exists(RuntimeRootDirectory))
            {
                foreach (var dir in Directory.EnumerateDirectories(RuntimeRootDirectory))
                {
                    if (Path.GetFileName(dir).StartsWith(".", StringComparison.Ordinal)) continue;
                    if (TryReadRuntime(dir) is { } found)
                        return found;
                }
            }
        }
        catch
        {
            // Broken metadata reads as not installed rather than crashing startup.
        }
        return null;
    }

    public bool IsPinnedVersionInstalled =>
        GetInstalled() is { } installed
        && string.Equals(installed.Version, PinnedVersion, StringComparison.Ordinal);

    public async Task<InstalledComputerUseRuntime> DownloadAndInstallAsync(
        Func<InstalledComputerUseRuntime, CancellationToken, Task>? probe = null,
        IProgress<SandboxProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (!IsSupportedPlatform)
            throw new PlatformNotSupportedException("当前版本仅支持 Windows x64 系统的计算机使用能力。");

        await _storageOperation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await DownloadAndInstallCoreAsync(probe, progress, ct).ConfigureAwait(false);
        }
        finally
        {
            _storageOperation.Release();
        }
    }

    public async Task UninstallAsync(Func<Task>? stopRuntime = null, CancellationToken ct = default)
    {
        await _storageOperation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (stopRuntime is not null)
                await stopRuntime().ConfigureAwait(false);

            TryDeleteFile(InstalledMetadataPath);
            DeleteDirectoryBestEffort(RuntimeRootDirectory);
            DeleteDirectoryBestEffort(ArchiveRootDirectory);
            DeleteDirectoryBestEffort(IsolatedHomeDirectory);
        }
        finally
        {
            _storageOperation.Release();
        }
    }

    public long GetStorageUsageBytes() => DiskFootprint.Measure(BaseDirectory);

    private async Task<InstalledComputerUseRuntime> DownloadAndInstallCoreAsync(
        Func<InstalledComputerUseRuntime, CancellationToken, Task>? probe,
        IProgress<SandboxProgress>? progress,
        CancellationToken ct)
    {
        var existing = GetInstalled();
        if (existing is not null
            && string.Equals(existing.Version, PinnedVersion, StringComparison.Ordinal))
        {
            if (probe is not null)
            {
                progress?.Report(new SandboxProgress("probe", 0.9, "正在检测驱动"));
                await probe(existing, ct).ConfigureAwait(false);
            }
            progress?.Report(new SandboxProgress("done", 1.0, "已就绪"));
            return existing;
        }

        Directory.CreateDirectory(BaseDirectory);
        Directory.CreateDirectory(RuntimeRootDirectory);
        Directory.CreateDirectory(ArchiveRootDirectory);
        Directory.CreateDirectory(IsolatedHomeDirectory);

        var archivePath = Path.Combine(ArchiveRootDirectory, ArchiveFileName);
        if (!await SandboxArchive.VerifySha256Async(archivePath, ExpectedSha256, ct).ConfigureAwait(false))
        {
            var partPath = archivePath + ".part";
            TryDeleteFile(partPath);
            try
            {
                try
                {
                    await DownloadBoundedAsync(_downloadUrl, partPath, progress, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (_downloadUrl == DefaultDownloadUrl && !ct.IsCancellationRequested
                    && ex is HttpRequestException or HttpIOException or OperationCanceledException)
                {
                    await DownloadBoundedAsync(OfficialDownloadUrl, partPath, progress, ct)
                        .ConfigureAwait(false);
                }
                progress?.Report(new SandboxProgress("verify", 0.78, "正在校验安装包"));
                if (!await SandboxArchive.VerifySha256Async(partPath, ExpectedSha256, ct).ConfigureAwait(false))
                {
                    TryDeleteFile(partPath);
                    throw new InvalidOperationException($"{Label} SHA-256 校验失败，已放弃安装。");
                }
                File.Move(partPath, archivePath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(partPath);
                throw;
            }
        }

        progress?.Report(new SandboxProgress("extract", 0.84, "正在安装"));
        ct.ThrowIfCancellationRequested();

        var staging = Path.Combine(RuntimeRootDirectory, $".staging-{Guid.NewGuid():N}");
        var targetName = SafeSegment(PinnedVersion);
        var target = Path.Combine(RuntimeRootDirectory, targetName);
        var backup = Path.Combine(RuntimeRootDirectory, $".backup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);

        try
        {
            ZipLimits.ExtractSafely(archivePath, staging, MaxExtractEntries, MaxExtractBytes);
            var payloadRoot = LocatePayloadRoot(staging);
            if (payloadRoot is null)
                throw new InvalidOperationException($"{Label}压缩包缺少必要的运行文件（{DriverExeName} / {UiaHelperExeName}）。");

            if (!File.Exists(Path.Combine(payloadRoot, "LICENSE")))
                throw new InvalidOperationException($"{Label}压缩包缺少许可文件 LICENSE。");

            // Windows can keep a just-executed image locked. Move before starting
            // the probe. GetInstalled ignores the new directory until stamped.
            var movedNew = false;
            var movedOldToBackup = false;
            try
            {
                if (Directory.Exists(target))
                {
                    Directory.Move(target, backup);
                    movedOldToBackup = true;
                }

                Directory.Move(payloadRoot, target);
                movedNew = true;
                if (probe is not null)
                {
                    progress?.Report(new SandboxProgress("probe", 0.92, "正在检测驱动"));
                    await probe(BuildRuntimeRecord(PinnedVersion, target), ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                var stamp = new RuntimeStamp(PinnedVersion, PinnedArchitecture, DriverExeName, UiaHelperExeName, DateTimeOffset.UtcNow);
                File.WriteAllText(Path.Combine(target, StampFileName), JsonSerializer.Serialize(stamp, JsonOptions), new UTF8Encoding(false));
                WriteActiveMetadata(new InstalledMetadata(PinnedVersion, PinnedArchitecture, targetName, DateTimeOffset.UtcNow));
            }
            catch
            {
                if (movedNew)
                {
                    TryDeleteFile(Path.Combine(target, StampFileName));
                    DeleteDirectoryBestEffort(target);
                }
                if (movedOldToBackup && !Directory.Exists(target) && Directory.Exists(backup))
                {
                    try { Directory.Move(backup, target); } catch { /* best effort restore */ }
                }
                throw;
            }

            if (Directory.Exists(backup))
                DeleteDirectoryBestEffort(backup);

            ReclaimSuperseded(keepDirectory: target, keepArchive: archivePath);
            progress?.Report(new SandboxProgress("done", 1.0, "已就绪"));
            return GetInstalled() ?? throw new InvalidOperationException($"{Label}安装完成后校验失败。");
        }
        finally
        {
            if (Directory.Exists(staging))
                DeleteDirectoryBestEffort(staging);
        }
    }

    private async Task DownloadBoundedAsync(string url, string destinationPath, IProgress<SandboxProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new SandboxProgress("connect", 0.02, url == _downloadUrl ? "正在连接下载源" : "正在切换下载源"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("MolaGPT-Desktop");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength;
        if (totalBytes is > MaxDownloadBytes)
            throw new InvalidOperationException($"{Label}文件大小超出预期上限。");

        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var file = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long downloaded = 0;
        var lastReport = Environment.TickCount64;
        int read;
        while (true)
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            read = await body.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (read == 0) break;
            downloaded += read;
            if (downloaded > MaxDownloadBytes)
                throw new InvalidOperationException($"{Label}下载体积超出安全上限，已中止。");

            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

            var now = Environment.TickCount64;
            if (now - lastReport >= 180 || (totalBytes is > 0 && downloaded >= totalBytes.Value))
            {
                lastReport = now;
                var expected = totalBytes is > 0 ? totalBytes.Value : EstimatedDownloadBytes;
                var ratio = Math.Clamp((double)downloaded / expected, 0, 1);
                var fraction = 0.05 + ratio * 0.70;
                progress?.Report(new SandboxProgress("download", fraction,
                    $"{downloaded / 1048576d:0.0} / {expected / 1048576d:0.0} MB"));
            }
        }
    }

    private InstalledComputerUseRuntime? TryReadRuntime(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        var stampPath = Path.Combine(directory, StampFileName);
        if (!File.Exists(stampPath)) return null;

        RuntimeStamp? stamp;
        try { stamp = JsonSerializer.Deserialize<RuntimeStamp>(File.ReadAllText(stampPath), JsonOptions); }
        catch { return null; }

        if (stamp is null
            || string.IsNullOrWhiteSpace(stamp.Version)
            || !string.Equals(stamp.Architecture, PinnedArchitecture, StringComparison.OrdinalIgnoreCase))
            return null;

        var driverExe = Path.Combine(directory, stamp.DriverExecutable ?? DriverExeName);
        var uiaExe = Path.Combine(directory, stamp.UiaHelperExecutable ?? UiaHelperExeName);
        if (!File.Exists(driverExe) || !File.Exists(uiaExe)) return null;

        return new InstalledComputerUseRuntime(stamp.Version, stamp.Architecture, directory, driverExe, uiaExe, IsolatedHomeDirectory);
    }

    private InstalledComputerUseRuntime BuildRuntimeRecord(string version, string directory) =>
        new(
            version,
            PinnedArchitecture,
            directory,
            Path.Combine(directory, DriverExeName),
            Path.Combine(directory, UiaHelperExeName),
            IsolatedHomeDirectory);

    private static string? LocatePayloadRoot(string stagingDir)
    {
        if (HasRequiredBinaries(stagingDir)) return stagingDir;
        foreach (var child in Directory.EnumerateDirectories(stagingDir))
        {
            if (HasRequiredBinaries(child)) return child;
        }
        return null;
    }

    private static bool HasRequiredBinaries(string directory) =>
        File.Exists(Path.Combine(directory, DriverExeName))
        && File.Exists(Path.Combine(directory, UiaHelperExeName));

    private void WriteActiveMetadata(InstalledMetadata metadata)
    {
        var temp = InstalledMetadataPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(metadata, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, InstalledMetadataPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    private void ReclaimSuperseded(string keepDirectory, string keepArchive)
    {
        var keepFull = Path.GetFullPath(keepDirectory);
        if (Directory.Exists(RuntimeRootDirectory))
        {
            foreach (var dir in Directory.EnumerateDirectories(RuntimeRootDirectory))
            {
                if (string.Equals(Path.GetFullPath(dir), keepFull, StringComparison.OrdinalIgnoreCase)) continue;
                TryDeleteFile(Path.Combine(dir, StampFileName));
                DeleteDirectoryBestEffort(dir);
            }
        }

        var keepArchiveFull = Path.GetFullPath(keepArchive);
        if (Directory.Exists(ArchiveRootDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(ArchiveRootDirectory))
            {
                if (string.Equals(Path.GetFullPath(file), keepArchiveFull, StringComparison.OrdinalIgnoreCase)) continue;
                TryDeleteFile(file);
            }
        }
    }

    private static string SafeSegment(string value)
    {
        var cleaned = value.Trim();
        if (cleaned.Length == 0
            || cleaned.Contains(Path.DirectorySeparatorChar)
            || cleaned.Contains(Path.AltDirectorySeparatorChar)
            || cleaned.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException("非法版本目录名。");
        return cleaned;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void DeleteDirectoryBestEffort(string path)
    {
        if (!Directory.Exists(path)) return;
        DiskFootprint.Delete(path);
    }

    private sealed record InstalledMetadata(
        string Version,
        string Architecture,
        string DirectoryName,
        DateTimeOffset InstalledAtUtc);

    private sealed record RuntimeStamp(
        string Version,
        string Architecture,
        string? DriverExecutable,
        string? UiaHelperExecutable,
        DateTimeOffset InstalledAtUtc);
}

public sealed record InstalledComputerUseRuntime(
    string Version,
    string Architecture,
    string Directory,
    string DriverExecutablePath,
    string UiaHelperExecutablePath,
    string IsolatedHomeDirectory);
