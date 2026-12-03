using System.IO;

namespace MolaGPT.Core.Chat.Tools;

/// <summary>
/// Decides whether a path a tool is about to touch lies inside the conversation's
/// working directory, and — when it does not — produces the prefixes a user can
/// grant instead of being asked again.
///
/// Every check here runs on a <b>resolved absolute path</b>, never on the argument
/// the model wrote. <c>notes.txt</c>, <c>..\..\.ssh\id_rsa</c> and <c>C:\Windows</c>
/// are indistinguishable as strings in a tool call and land in very different
/// places; deciding on the raw value is how a sandbox gets walked out of, and it
/// is also how an approval dialog ends up showing the user something other than
/// what the tool will open.
/// </summary>
public static class WorkspaceScope
{
    /// <summary>
    /// Absolute, separator-normalised, no trailing separator. Returns null for
    /// anything that cannot be turned into a path at all — callers treat null as
    /// "outside", never as "inside".
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var full = Path.GetFullPath(path.Trim().Trim('"', '\''));
            var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // A drive root trims down to "C:" — put the separator back so it
            // cannot prefix-match "C:\Users" against "C:\Users2".
            return trimmed.Length == 0 || trimmed.EndsWith(':') ? trimmed + Path.DirectorySeparatorChar : trimmed;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The path with every symbolic link and junction along it replaced by what
    /// it points to: the place opening it would actually reach. A link inside the
    /// workspace or a granted folder can lead anywhere, so every scope decision is
    /// taken on this, not on the path as written.
    ///
    /// Followed one hop at a time from the link's own reparse data, never by
    /// opening the target. Null when the answer is not safe to give: a cycle, too
    /// many hops, or a link to a network or device path — merely looking at what a
    /// network target is would already connect to that server with the user's
    /// credentials. A network path given directly is returned untouched.
    /// </summary>
    public static string? ResolveLinks(string? path)
    {
        var current = Normalize(path);
        for (var hops = 0; current is not null && hops <= MaxLinkHops; hops++)
        {
            var root = Path.GetPathRoot(current);
            if (string.IsNullOrEmpty(root)) return null;
            // A network path as given is left as it is — walking it would
            // connect before anyone approved it; reached through a link, refused.
            if (IsNetworkOrDevice(root)) return hops == 0 ? current : null;

            var parts = current[root.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var prefix = root;
            string? redirected = null;
            for (var i = 0; i < parts.Length && redirected is null; i++)
            {
                var next = Path.Combine(prefix, parts[i]);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(next); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Nothing exists from here on, so nothing further can redirect.
                    return current;
                }

                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    FileSystemInfo entry = attributes.HasFlag(FileAttributes.Directory)
                        ? new DirectoryInfo(next)
                        : new FileInfo(next);
                    // Null for reparse points that are not links, such as cloud
                    // placeholders: those are the file itself.
                    if (entry.LinkTarget is { } target)
                    {
                        var resolved = LocalForm(Path.GetFullPath(target, Path.GetDirectoryName(next)!));
                        if (resolved is null) return null;
                        redirected = Normalize(Path.Combine([resolved, .. parts[(i + 1)..]]));
                        if (redirected is null) return null;
                    }
                }
                prefix = next;
            }

            if (redirected is null) return current;
            current = redirected;
        }
        return null;
    }

    private const int MaxLinkHops = 32;

    internal static string RequireUnchangedPath(string path)
    {
        if (!string.Equals(ResolveLinks(path), path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("路径在权限检查后发生了变化，请重新请求访问。");
        return path;
    }

    private static bool IsNetworkOrDevice(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    /// <summary>A link target as an ordinary local path: <c>\\?\C:\x</c> becomes
    /// <c>C:\x</c>; network and device targets give null.</summary>
    private static string? LocalForm(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)
            && path.Length >= 6 && char.IsAsciiLetter(path[4]) && path[5] == ':')
            path = path[4..];
        return IsNetworkOrDevice(path) ? null : path;
    }

    /// <summary>True when <paramref name="fullPath"/> is <paramref name="prefix"/>
    /// itself or sits underneath it.</summary>
    public static bool Covers(string? prefix, string? fullPath)
    {
        var root = Normalize(prefix);
        var target = Normalize(fullPath);
        if (root is null || target is null) return false;

        if (string.Equals(root, target, StringComparison.OrdinalIgnoreCase)) return true;

        // A drive prefix already ends in a separator; anything else needs one
        // added so "D:\report" does not swallow "D:\reports".
        var boundary = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return target.StartsWith(boundary, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True only when there is a workspace and the target is in it. No workspace
    /// means nothing is inside — the safe direction, since the alternative would
    /// silently auto-approve the whole disk for a conversation that has not made
    /// its working directory yet.
    /// </summary>
    public static bool IsInside(string? workspaceRoot, string? fullPath) =>
        Covers(workspaceRoot, fullPath);

    /// <summary>
    /// The folder a "remember this folder" grant should cover: the target itself
    /// when it is a directory, otherwise the directory holding it. Falls back to
    /// the drive for a path with no parent.
    /// </summary>
    public static string? FolderPrefix(string? fullPath)
    {
        var target = Normalize(fullPath);
        if (target is null) return null;

        try
        {
            if (Directory.Exists(target)) return target;
            var parent = Path.GetDirectoryName(target);
            return Normalize(parent) ?? DrivePrefix(target);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The volume root, so "记住整个磁盘" has something to record. Null for
    /// a UNC path, which has no drive to grant — the folder is the widest offer.</summary>
    public static string? DrivePrefix(string? fullPath)
    {
        var target = Normalize(fullPath);
        if (target is null) return null;

        try
        {
            var root = Path.GetPathRoot(target);
            if (string.IsNullOrWhiteSpace(root)) return null;
            // \\server\share is a root but not a drive; granting it would be a
            // grant over a whole file server, which is not what "磁盘" offers.
            return root!.StartsWith(@"\\", StringComparison.Ordinal) ? null : Normalize(root);
        }
        catch
        {
            return null;
        }
    }
}
