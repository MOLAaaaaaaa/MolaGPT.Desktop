using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MolaGPT.Core.Chat.Tools;

namespace MolaGPT.Core.Chat.LocalTools;

/// <summary>
/// Read-only local file tools exposed to BYOK chats: <c>read_file</c>,
/// <c>glob_files</c>, <c>grep_files</c>. Pure C#, no shell/script backend — a
/// future PowerShell/Python backend can layer on without changing this surface.
///
/// All three are read-only and default-allowed (no approval prompt). The only
/// gate is a path deny-list (shared with the Python tool's
/// <c>DeniedPathPrefixes</c>): a target under a denied prefix is refused with a
/// friendly error rather than read.
///
/// Results are returned as plain objects; <see cref="LocalToolRegistry"/>
/// serializes them with the shared JSON options.
/// </summary>
internal static class FileToolset
{
    private const int MaxReadLines = 2000;
    private const int MaxReadBytes = 5 * 1024 * 1024;
    private const int DefaultGlobLimit = 200;
    private const int MaxGlobLimit = 1000;
    private const int DefaultGrepMatches = 100;
    private const int MaxGrepMatches = 500;
    private const int GrepLineClip = 400;

    /// <summary>Upper bound on requested context lines. Context multiplies the
    /// payload by (1 + 2n) per hit, so a large value plus a large match cap would
    /// crowd out the rest of the conversation.</summary>
    private const int MaxGrepContextLines = 10;

    private const int MaxGrepFileBytes = 4 * 1024 * 1024;

    /// <summary>Per-line match budget. The pattern comes from the model, and one
    /// catastrophic backtrack on one long line would otherwise outlast the whole
    /// traversal budget, which is only checked between files.</summary>
    private static readonly TimeSpan GrepMatchTimeout = TimeSpan.FromMilliseconds(200);

    // Traversal budget (Glob/Grep). A large scope (e.g. C:\) would otherwise
    // walk the whole disk; we stop early and return a partial result flagged
    // timed_out/truncated so the model narrows its scope. The CancellationToken
    // (user "stop" / stream cancel) aborts immediately via OperationCanceledException.
    private static readonly TimeSpan TraversalBudget = TimeSpan.FromSeconds(8);
    private const int MaxScannedEntries = 50_000;

    private static string Clip(string line) =>
        line.Length > GrepLineClip ? line[..GrepLineClip] + "…" : line;

    private static string ReadTextShared(string path)
    {
        // Python task logs stay open for writing until the process exits.
        using var stream = new FileStream(WorkspaceScope.RequireUnchangedPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>The lines in [from, to], clamped to the file. Clipped like matches
    /// are, so one long line of context cannot dwarf the hit it belongs to.</summary>
    private static string[] Surrounding(string[] lines, int from, int to)
    {
        from = Math.Max(from, 0);
        to = Math.Min(to, lines.Length - 1);
        if (to < from) return Array.Empty<string>();

        var slice = new string[to - from + 1];
        for (var i = from; i <= to; i++) slice[i - from] = Clip(lines[i]);
        return slice;
    }

    private static readonly Regex BinaryProbe = new("\0", RegexOptions.Compiled);

    /// <summary>Bounds a directory walk by wall-clock time, scanned-entry count,
    /// and cancellation. <see cref="ShouldStop"/> returns true once any limit is
    /// hit; <see cref="Exhausted"/> records that a budget (not cancellation) ended
    /// the walk so the caller can flag the result as partial.</summary>
    private sealed class TraversalLimit
    {
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private readonly CancellationToken _ct;
        private int _scanned;

        public TraversalLimit(CancellationToken ct) => _ct = ct;
        public bool Exhausted { get; private set; }

        public bool ShouldStop()
        {
            _ct.ThrowIfCancellationRequested(); // user stop → abort the whole call
            if (Exhausted) return true;
            if (++_scanned > MaxScannedEntries || _sw.Elapsed > TraversalBudget)
                Exhausted = true;
            return Exhausted;
        }
    }

    public static object ReadFile(
        string? path,
        int? offset,
        int? limit,
        IReadOnlyList<string> deniedPrefixes,
        string? workspaceRoot = null,
        CancellationToken ct = default,
        string? approvedPath = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Error("read_file 需要 path 参数。");

        var full = ResolveAndGuard(path!, deniedPrefixes, workspaceRoot, approvedPath, out var denyError);
        if (full is null)
            return denyError!;

        if (!File.Exists(full))
            return Error($"文件不存在：{full}");

        try
        {
            var info = new FileInfo(full);
            if (info.Length > MaxReadBytes)
                return Error($"文件过大（{info.Length / 1024}KB），超过 {MaxReadBytes / 1024 / 1024}MB 上限，无法读取。");

            var raw = ReadTextShared(full);
            if (raw.Length > 0 && BinaryProbe.IsMatch(raw))
                return Error("该文件看起来是二进制文件，无法作为文本读取。");

            var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var totalLines = lines.Length;

            var start = Math.Max(0, (offset ?? 1) - 1); // offset is 1-based
            if (start >= totalLines && totalLines > 0)
                start = totalLines - 1;
            var take = limit is { } l && l > 0 ? Math.Min(l, MaxReadLines) : MaxReadLines;
            var slice = lines.Skip(start).Take(take).ToArray();
            var truncated = start + slice.Length < totalLines;

            return new
            {
                success = true,
                source = "local_read_file",
                path = full,
                offset = start + 1,
                line_count = slice.Length,
                total_lines = totalLines,
                truncated,
                content = string.Join("\n", slice)
            };
        }
        catch (Exception ex)
        {
            return Error($"读取失败：{ex.Message}");
        }
    }

    public static object Glob(
        string? pattern,
        string? path,
        int? limit,
        IReadOnlyList<string> deniedPrefixes,
        string? workspaceRoot = null,
        CancellationToken ct = default,
        string? approvedPath = null)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return Error("glob_files 需要 pattern 参数（如 **/*.cs）。");

        var root = ResolveRoot(path, deniedPrefixes, workspaceRoot, approvedPath, out var denyError);
        if (root is null)
            return denyError!;

        var cap = limit is { } l && l > 0 ? Math.Min(l, MaxGlobLimit) : DefaultGlobLimit;
        try
        {
            var regex = GlobToRegex(pattern!);
            var limiter = new TraversalLimit(ct);
            var matches = new List<(string Path, DateTime Mtime)>();
            foreach (var file in EnumerateFilesSafe(root, limiter))
            {
                var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (!regex.IsMatch(rel) && !regex.IsMatch(Path.GetFileName(file)))
                    continue;
                if (IsDenied(file, deniedPrefixes))
                    continue;
                DateTime mtime;
                try { mtime = File.GetLastWriteTimeUtc(file); }
                catch { mtime = DateTime.MinValue; }
                matches.Add((file, mtime));
            }

            var ordered = matches.OrderByDescending(m => m.Mtime).Select(m => m.Path).ToList();
            var truncated = ordered.Count > cap || limiter.Exhausted;

            return new
            {
                success = true,
                source = "local_glob",
                pattern,
                root,
                count = Math.Min(ordered.Count, cap),
                // Known here because everything is enumerated before capping.
                total = ordered.Count,
                truncated,
                timed_out = limiter.Exhausted,
                note = limiter.Exhausted ? "搜索范围过大，已在限定时间内返回部分结果；请缩小 path 范围或使用更精确的 pattern。" : null,
                matches = ordered.Take(cap).ToArray()
            };
        }
        catch (Exception ex)
        {
            return Error($"查找失败：{ex.Message}");
        }
    }

    /// <param name="literal">Match <paramref name="pattern"/> as plain text. Without
    /// this a search for something containing regex punctuation has to be escaped
    /// correctly by the caller, and getting it wrong returns wrong results rather
    /// than an error — the worst failure mode a search tool can have.</param>
    /// <param name="context">Lines of surrounding context to include per hit, so a
    /// match can be judged without a follow-up read of every file.</param>
    public static object Grep(
        string? pattern,
        string? path,
        string? glob,
        bool ignoreCase,
        int? maxMatches,
        IReadOnlyList<string> deniedPrefixes,
        string? workspaceRoot = null,
        CancellationToken ct = default,
        bool literal = false,
        int? context = null,
        string? approvedPath = null)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return Error("grep_files 需要 pattern 参数。");

        var root = ResolveRoot(path, deniedPrefixes, workspaceRoot, approvedPath, out var denyError);
        if (root is null)
            return denyError!;

        var cap = maxMatches is { } m && m > 0 ? Math.Min(m, MaxGrepMatches) : DefaultGrepMatches;
        var contextLines = context is { } c && c > 0 ? Math.Min(c, MaxGrepContextLines) : 0;
        Regex regex;
        try
        {
            var opts = RegexOptions.Compiled | RegexOptions.CultureInvariant;
            if (ignoreCase) opts |= RegexOptions.IgnoreCase;
            regex = new Regex(literal ? Regex.Escape(pattern!) : pattern!, opts, GrepMatchTimeout);
        }
        catch (Exception ex)
        {
            return Error($"无效的正则表达式：{ex.Message}");
        }

        Regex? fileFilter = null;
        if (!string.IsNullOrWhiteSpace(glob))
        {
            try { fileFilter = GlobToRegex(glob!); }
            catch { fileFilter = null; }
        }

        try
        {
            var hits = new List<object>();
            var truncated = false;
            var capHit = false;
            var limiter = new TraversalLimit(ct);
            foreach (var file in EnumerateFilesSafe(root, limiter))
            {
                if (hits.Count >= cap) { truncated = true; capHit = true; break; }
                if (IsDenied(file, deniedPrefixes)) continue;
                if (fileFilter is not null)
                {
                    var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
                    if (!fileFilter.IsMatch(rel) && !fileFilter.IsMatch(Path.GetFileName(file)))
                        continue;
                }

                FileInfo info;
                try { info = new FileInfo(file); } catch { continue; }
                if (info.Length > MaxGrepFileBytes) continue;

                string[] lines;
                try
                {
                    var text = ReadTextShared(file);
                    if (text.Length > 0 && BinaryProbe.IsMatch(text)) continue;
                    lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                }
                catch { continue; }

                for (var i = 0; i < lines.Length; i++)
                {
                    if (!regex.IsMatch(lines[i])) continue;
                    var text = Clip(lines[i]);
                    hits.Add(contextLines == 0
                        ? (object)new { file, line = i + 1, text }
                        : new
                        {
                            file,
                            line = i + 1,
                            text,
                            before = Surrounding(lines, i - contextLines, i - 1),
                            after = Surrounding(lines, i + 1, i + contextLines),
                        });
                    if (hits.Count >= cap) { truncated = true; capHit = true; break; }
                }
            }

            truncated |= limiter.Exhausted;
            return new
            {
                success = true,
                source = "local_grep",
                pattern,
                root,
                count = hits.Count,
                truncated,
                // The cap that stopped the search, so the model can tell "there is more"
                // from "that is all of it" and narrow the pattern instead of concluding.
                limit_reached = capHit ? cap : (int?)null,
                timed_out = limiter.Exhausted,
                note = limiter.Exhausted ? "搜索范围过大，已在限定时间内返回部分结果；请缩小 path 范围或加 glob 过滤。" : null,
                matches = hits.ToArray()
            };
        }
        catch (RegexMatchTimeoutException)
        {
            return Error("正则表达式匹配超时，请改用更简单的模式（避免嵌套量词），或设置 literal=true 按字面搜索。");
        }
        catch (Exception ex)
        {
            return Error($"搜索失败：{ex.Message}");
        }
    }

    /// <summary>
    /// The absolute path a call is going to touch, resolved through the very same
    /// helpers the tools use. The permission layer asks for this before running
    /// anything, so the location shown in the approval dialog is the location that
    /// gets opened — resolving it a second way here would let the two disagree,
    /// and the dialog would then be describing a file nobody is about to read.
    ///
    /// Returns null when the call has no resolvable target (a missing or malformed
    /// argument); the tool itself will reject it a moment later with a proper error.
    /// </summary>
    public static string? ResolveApprovalTarget(string toolName, string? path, string? workspaceRoot)
    {
        var raw = string.IsNullOrWhiteSpace(path) ? null : path!.Trim().Trim('"', '\'');
        try
        {
            return toolName switch
            {
                "read_file" => raw is null ? null : WorkspaceScope.ResolveLinks(ResolvePath(raw, workspaceRoot, File.Exists)),
                "glob_files" or "grep_files" => WorkspaceScope.ResolveLinks(ResolveDirectory(raw, workspaceRoot)),
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    // ---- helpers ----

    private static object Error(string message) => new { success = false, source = "local_file_tool", error = message };

    private static string? ResolveAndGuard(
        string path,
        IReadOnlyList<string> denied,
        string? workspaceRoot,
        string? approvedPath,
        out object? error)
    {
        error = null;
        string? full;
        try
        {
            full = approvedPath is null
                ? WorkspaceScope.ResolveLinks(ResolvePath(path.Trim().Trim('"', '\''), workspaceRoot, File.Exists))
                : WorkspaceScope.RequireUnchangedPath(approvedPath);
        }
        catch (Exception ex) { error = Error($"无效路径：{ex.Message}"); return null; }
        if (full is null)
        {
            error = Error("路径经过无法安全解析的链接（网络位置或链接层级过深），已拒绝读取。");
            return null;
        }

        if (IsDenied(full, denied))
        {
            error = Error($"路径在拒绝列表内，已被策略拦截：{full}");
            return null;
        }
        return full;
    }

    private static string? ResolveRoot(
        string? path, IReadOnlyList<string> denied, string? workspaceRoot, string? approvedPath, out object? error)
    {
        error = null;
        var raw = string.IsNullOrWhiteSpace(path)
            ? null
            : path!.Trim().Trim('"', '\'');

        string? full;
        try
        {
            full = approvedPath is null
                ? WorkspaceScope.ResolveLinks(ResolveDirectory(raw, workspaceRoot))
                : WorkspaceScope.RequireUnchangedPath(approvedPath);
        }
        catch (Exception ex) { error = Error($"无效路径：{ex.Message}"); return null; }
        if (full is null)
        {
            error = Error("路径经过无法安全解析的链接（网络位置或链接层级过深），已拒绝读取。");
            return null;
        }

        if (!Directory.Exists(full))
        {
            error = Error($"目录不存在：{full}");
            return null;
        }
        if (IsDenied(full, denied))
        {
            error = Error($"目录在拒绝列表内，已被策略拦截：{full}");
            return null;
        }
        return full;
    }

    private static string ResolvePath(string raw, string? workspaceRoot, Func<string, bool> exists)
    {
        if (Path.IsPathRooted(raw))
            return Path.GetFullPath(raw);

        var workspaceCandidate = ResolveWorkspaceRelative(raw, workspaceRoot);
        if (workspaceCandidate is not null)
        {
            if (exists(workspaceCandidate))
                return workspaceCandidate;

            var currentCandidate = Path.GetFullPath(raw);
            if (exists(currentCandidate))
                return currentCandidate;

            return workspaceCandidate;
        }

        return Path.GetFullPath(raw);
    }

    private static string ResolveDirectory(string? raw, string? workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (TryNormalizeExistingDirectory(workspaceRoot, out var workspace))
                return workspace;

            return Directory.Exists(Directory.GetCurrentDirectory())
                ? Directory.GetCurrentDirectory()
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (Path.IsPathRooted(raw))
            return Path.GetFullPath(raw);

        var workspaceCandidate = ResolveWorkspaceRelative(raw, workspaceRoot);
        if (workspaceCandidate is not null)
        {
            if (Directory.Exists(workspaceCandidate))
                return workspaceCandidate;

            var currentCandidate = Path.GetFullPath(raw);
            if (Directory.Exists(currentCandidate))
                return currentCandidate;

            return workspaceCandidate;
        }

        return Path.GetFullPath(raw);
    }

    private static string? ResolveWorkspaceRelative(string raw, string? workspaceRoot)
    {
        if (!TryNormalizeExistingDirectory(workspaceRoot, out var workspace))
            return null;

        return Path.GetFullPath(Path.Combine(workspace, raw));
    }

    private static bool TryNormalizeExistingDirectory(string? path, out string full)
    {
        full = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return false;

        full = Path.GetFullPath(path);
        return true;
    }

    /// <param name="fullPath">Already link-resolved. Each prefix is compared both
    /// as written and link-resolved, so a denied file reached through a junction
    /// in its own parent folders is still denied.</param>
    private static bool IsDenied(string fullPath, IReadOnlyList<string> denied)
    {
        if (denied.Count == 0) return false;
        var normalized = fullPath.Replace('\\', '/');
        foreach (var prefix in denied)
        {
            if (string.IsNullOrWhiteSpace(prefix)) continue;
            string written;
            string? resolved;
            try
            {
                written = Path.GetFullPath(prefix.Trim());
                resolved = WorkspaceScope.ResolveLinks(written);
            }
            catch { continue; }
            foreach (var form in resolved is null ? [written] : new[] { written, resolved })
            {
                var full = form.Replace('\\', '/').TrimEnd('/');
                if (full.Length == 0) continue;
                if (normalized.Equals(full, StringComparison.OrdinalIgnoreCase)
                    || normalized.StartsWith(full + "/", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static IEnumerable<string> EnumerateFilesSafe(string root, TraversalLimit limit)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            if (limit.ShouldStop()) yield break; // time / scan-count budget or cancellation

            var dir = stack.Pop();
            var name = Path.GetFileName(dir.TrimEnd('\\', '/'));
            // Skip common heavy / noise directories.
            if (name is "node_modules" or ".git" or "bin" or "obj" or ".vs" or "__pycache__")
                continue;

            FileSystemInfo[] entries;
            try { entries = new DirectoryInfo(WorkspaceScope.RequireUnchangedPath(dir)).GetFileSystemInfos(); }
            catch { continue; }

            // Links are not followed: one inside the root can lead anywhere on
            // disk, and the walk is only allowed the tree it was given.
            var files = new List<string>();
            foreach (var entry in entries)
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && IsLink(entry)) continue;
                if (entry is DirectoryInfo) stack.Push(entry.FullName);
                else files.Add(entry.FullName);
            }

            foreach (var file in files)
            {
                if (limit.ShouldStop()) yield break;
                yield return file;
            }
        }
    }

    private static bool IsLink(FileSystemInfo entry)
    {
        try { return entry.LinkTarget is not null; }
        catch { return true; }
    }

    /// <summary>Translates a glob (supporting <c>**</c>, <c>*</c>, <c>?</c>) to a
    /// full-match regex against a forward-slash relative path.</summary>
    private static Regex GlobToRegex(string glob)
    {
        var normalized = glob.Replace('\\', '/').Trim();
        var sb = new StringBuilder("^");
        for (var i = 0; i < normalized.Length; i++)
        {
            var c = normalized[i];
            switch (c)
            {
                case '*':
                    if (i + 1 < normalized.Length && normalized[i + 1] == '*')
                    {
                        sb.Append(".*");
                        i++;
                        if (i + 1 < normalized.Length && normalized[i + 1] == '/') i++;
                    }
                    else sb.Append("[^/]*");
                    break;
                case '?': sb.Append("[^/]"); break;
                case '.': sb.Append("\\."); break;
                case '/': sb.Append('/'); break;
                default:
                    if (!char.IsLetterOrDigit(c)) sb.Append('\\');
                    sb.Append(c);
                    break;
            }
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
