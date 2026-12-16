using System.IO.Compression;

namespace MolaGPT.Core.Disk;

/// <summary>
/// Reads and extracts ZIP files someone else made — an imported skill, a
/// character package — without trusting the sizes they declare. Bytes are
/// counted as they leave the decompressor, so a small archive that inflates to
/// gigabytes stops at the budget instead of filling memory or the disk.
/// </summary>
public static class ZipLimits
{
    /// <summary>One entry, read whole, at most <paramref name="maxBytes"/>.</summary>
    public static byte[] ReadEntry(ZipArchiveEntry entry, int maxBytes)
    {
        if (entry.Length > maxBytes) throw TooLarge(entry.FullName);
        using var input = entry.Open();
        using var output = new MemoryStream();
        Copy(input, output, maxBytes, entry.FullName);
        return output.ToArray();
    }

    /// <summary>
    /// Extracts every entry under <paramref name="destination"/>. Refuses an
    /// entry whose path escapes it (zip-slip), more than
    /// <paramref name="maxEntries"/> entries, and more than
    /// <paramref name="maxTotalBytes"/> of output in all. What was written before
    /// a refusal is left for the caller's cleanup.
    /// </summary>
    public static void ExtractSafely(string archivePath, string destination, int maxEntries, long maxTotalBytes)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count > maxEntries)
            throw new InvalidDataException($"压缩包条目过多（超过 {maxEntries} 个）。");

        var root = Path.GetFullPath(destination);
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var remaining = maxTotalBytes;
        foreach (var entry in archive.Entries)
        {
            if (IsLinkEntry(entry) || Path.IsPathRooted(entry.FullName))
                throw new InvalidOperationException("压缩包包含非法路径或链接。");

            var target = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!target.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(target, root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("压缩包包含非法路径。");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            if (entry.Length > remaining) throw TooLarge(entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            remaining -= Copy(input, output, remaining, entry.FullName);
        }
    }

    private static bool IsLinkEntry(ZipArchiveEntry entry)
    {
        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        if (unixMode == 0xA000) return true; // S_IFLNK
        var dosAttrs = entry.ExternalAttributes & 0xFFFF;
        return (dosAttrs & (int)FileAttributes.ReparsePoint) != 0;
    }

    private static long Copy(Stream input, Stream output, long budget, string name)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > budget) throw TooLarge(name);
            output.Write(buffer, 0, read);
        }
        return total;
    }

    private static InvalidDataException TooLarge(string name) =>
        new($"压缩包内容解压后过大：{name}");
}
