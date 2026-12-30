using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace MolaGPT.Desktop.Services;

public static partial class DiagnosticLog
{
    private const int MaxBytes = 1024 * 1024;
    private const int QueueCapacity = 4096;
    [GeneratedRegex(
        @"\b(Authorization\s*[:=]\s*)(?:Bearer\s+)?[A-Za-z0-9._~+/\-]+=*|\b(Bearer)\s+[A-Za-z0-9._~+/\-]+=*|([?&](?:code|token|jwt|access_token|refresh_token|api[_-]?key|apikey|password|secret)=)([^&\s\]""')]+)|\b((?:api[_-]?key|apikey|token|jwt|password|secret)\s*[:=]\s*)([^\s,;]+)|\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\b|\b(?:sk|sess)-[A-Za-z0-9_-]{12,}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretsRegex();
    private static readonly Channel<Entry> Queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(QueueCapacity)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private const int MinuteBytes = 256 * 1024;
    private const int RetainedBytes = 30 * MaxBytes;
    private static readonly SemaphoreSlim FlushSignal = new(0);
    private static readonly Dictionary<FailureKey, FailureWindow> Failures = [];
    private static readonly Timer FailureTimer = new(_ => SummarizeFailures(flush: false));
    private static long _limitedUntil;
    private static long _dropped;
    private static readonly Lazy<Task> Worker = new(() => Task.Run(ConsumeAsync));
    public static string SessionDirectory { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MolaGPT", "Logs",
        DateTime.Now.ToString("yyyy-MM-dd"), $"{DateTime.Now:HHmmss}-{Environment.ProcessId}-{Guid.NewGuid():N}");

    public static void Write(string tag, string message) =>
        Enqueue(tag, message, priority: tag is "crash" or "watchdog");

    private static void Enqueue(string tag, string message, bool priority)
    {
        if (!priority && Environment.TickCount64 < Volatile.Read(ref _limitedUntil))
        {
            Interlocked.Increment(ref _dropped);
            return;
        }
        if (message.Length > 16_384) message = message[..16_384] + " [truncated]";
        _ = Worker.Value;
        var entry = new Entry(DateTime.Now, tag, message, null, priority);
        if (Queue.Writer.TryWrite(entry)) return;
        if (priority)
        {
            // Queue the critical record ahead of any following flush barrier.
            _ = Queue.Writer.WriteAsync(entry).AsTask();
            FlushSignal.Release();
        }
        else Interlocked.Increment(ref _dropped);
    }

    internal static void WriteProcessEnd(string tag, System.Diagnostics.Process process, bool stopping)
    {
        try
        {
            var exit = process.HasExited ? process.ExitCode.ToString() : "stream-closed";
            Write(tag, $"pid={process.Id} exit={exit} stopping={stopping}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            WriteFailure(tag, "read process exit", ex);
        }
    }

    public static void WriteFailure(string tag, string operation, Exception error)
    {
        var key = new FailureKey(tag, operation, error.GetType(), error.HResult,
            (error as HttpRequestException)?.StatusCode);
        lock (Failures)
        {
            if (Failures.TryGetValue(key, out var window))
            {
                window.Repeats++;
                return;
            }
            if (Failures.Count >= 256 || Environment.TickCount64 < Volatile.Read(ref _limitedUntil))
            {
                Interlocked.Increment(ref _dropped);
                return;
            }
            if (Failures.Count == 0) FailureTimer.Change(60_000, Timeout.Infinite);
            Failures.Add(key, new FailureWindow());
        }

        // Exception messages from renderers and HTTP clients can contain document data or paths.
        var details = new StringBuilder(operation);
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            details.Append($" type={cause.GetType().FullName} hresult=0x{cause.HResult:X8}");
            if (cause is HttpRequestException { StatusCode: { } status }) details.Append($" http={(int)status}");
            details.AppendLine().Append(new System.Diagnostics.StackTrace(cause, fNeedFileInfo: false));
        }
        Write(tag, details.ToString());
    }

    private readonly record struct FailureKey(string Tag, string Operation, Type Type, int HResult,
        System.Net.HttpStatusCode? Status);

    private sealed class FailureWindow
    {
        public readonly long Deadline = Environment.TickCount64 + 60_000;
        public int Repeats;
    }

    private static void SummarizeFailures(bool flush)
    {
        lock (Failures)
        {
            var now = Environment.TickCount64;
            var next = long.MaxValue;
            foreach (var (key, window) in Failures)
            {
                if (!flush && now < window.Deadline)
                {
                    next = Math.Min(next, window.Deadline);
                    continue;
                }
                Failures.Remove(key);
                if (window.Repeats == 0) continue;
                // At most one short summary per tracked failure, even if normal logs hit the cap.
                var operation = key.Operation.Length > 128 ? key.Operation[..128] : key.Operation;
                var http = key.Status is { } status ? $" http={(int)status}" : "";
                Enqueue(key.Tag, $"{operation} type={key.Type.Name} hresult=0x{key.HResult:X8}{http} repeated={window.Repeats}", priority: true);
            }
            FailureTimer.Change(next == long.MaxValue ? Timeout.Infinite : next - now, Timeout.Infinite);
        }
    }

    public static void Flush()
    {
        SummarizeFailures(flush: true);
        if (!Worker.IsValueCreated) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var queued = Queue.Writer.WriteAsync(new Entry(default, "", "", completion), timeout.Token);
            FlushSignal.Release();
            queued.AsTask().GetAwaiter().GetResult();
            completion.Task.Wait(timeout.Token);
        }
        catch (OperationCanceledException) { }
    }

    public static string LogsRoot { get; } = Directory.GetParent(SessionDirectory)!.Parent!.FullName;

    /// <summary>Logs of earlier runs. The running session's directory is left out:
    /// it is being written, and a crash report would need it.</summary>
    public static IReadOnlyList<string> ListPastSessionPaths()
    {
        var paths = new List<string>();
        try
        {
            foreach (var day in new DirectoryInfo(LogsRoot).EnumerateDirectories())
            {
                if (day.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || !DateTime.TryParseExact(day.Name, "yyyy-MM-dd", null,
                        System.Globalization.DateTimeStyles.None, out _)) continue;
                paths.AddRange(day.EnumerateDirectories()
                    .Where(session => !session.Attributes.HasFlag(FileAttributes.ReparsePoint)
                                      && Regex.IsMatch(session.Name, @"^\d{6}-\d+-[0-9a-f]{32}$")
                                      && !string.Equals(session.FullName, SessionDirectory, StringComparison.OrdinalIgnoreCase))
                    .Select(session => session.FullName));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return paths;
    }

    /// <summary>
    /// Log files earlier builds wrote straight into the data directory and never
    /// rotated away: one <c>animation-performance-&lt;pid&gt;.log</c> per launch, the
    /// single-file <c>app.log</c>, and the WPF-era <c>perf.log</c> with its
    /// <c>perf.on</c> switch. Nothing writes or reads any of them now. Matched by
    /// exact name so nothing else in that directory can be caught.
    /// </summary>
    public static IReadOnlyList<string> ListLegacyLogPaths()
    {
        try
        {
            var dataRoot = Directory.GetParent(LogsRoot)!.FullName;
            return Directory.EnumerateFiles(dataRoot)
                .Where(path => LegacyLogNameRegex().IsMatch(System.IO.Path.GetFileName(path)))
                .ToArray();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    [GeneratedRegex(
        @"^(?:animation-performance-\d+\.log|app\.log|perf\.log|perf\.on)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LegacyLogNameRegex();

    // Keep room for the next rotation. Never remove the live session or unrelated files.
    private static void TrimHistory()
    {
        try
        {
            var cutoff = DateTime.Today.AddDays(-14).ToString("yyyy-MM-dd");
            var retained = new DirectoryInfo(SessionDirectory).EnumerateFiles("*.log*").Sum(file => file.Length);
            foreach (var path in ListPastSessionPaths().OrderDescending(StringComparer.Ordinal))
            {
                var session = new DirectoryInfo(path);
                var expired = string.CompareOrdinal(session.Parent!.Name, cutoff) < 0;
                foreach (var file in session.EnumerateFiles())
                {
                    if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                        || !(file.Name.EndsWith(".log") || file.Name.EndsWith(".log.1"))) continue;
                    if (expired || retained + file.Length > RetainedBytes - MaxBytes) file.Delete();
                    else retained += file.Length;
                }
                if (!session.EnumerateFileSystemInfos().Any()) session.Delete();
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task ConsumeAsync()
    {
        try
        {
            Directory.CreateDirectory(SessionDirectory);
            var nextWindow = Environment.TickCount64 + 60_000;
            var remaining = MinuteBytes;
            var sinceTrim = MaxBytes;
            Task trim = Task.CompletedTask;
            var backlog = false;
            while (await Queue.Reader.WaitToReadAsync())
            {
                // No periodic wake-ups when the queue is empty. Crash/exit bypass the delay.
                if (!backlog) await FlushSignal.WaitAsync(500);
                var batches = new Dictionary<string, StringBuilder>();
                var completions = new List<TaskCompletionSource>();
                var count = 0;
                while (count < QueueCapacity && Queue.Reader.TryRead(out var entry))
                {
                    count++;
                    if (entry.Completion is not null) { completions.Add(entry.Completion); continue; }
                    if (Environment.TickCount64 >= nextWindow)
                    {
                        nextWindow = Environment.TickCount64 + 60_000;
                        remaining = MinuteBytes;
                    }
                    if (!entry.Priority && remaining <= 0)
                    {
                        Interlocked.Increment(ref _dropped);
                        continue;
                    }
                    var line = $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {Sanitize(entry.Tag)} {Sanitize(entry.Message)}\n";
                    var bytes = Encoding.UTF8.GetByteCount(line);
                    if (!entry.Priority)
                    {
                        remaining -= bytes;
                        if (remaining <= 0) Volatile.Write(ref _limitedUntil, nextWindow);
                        if (remaining < 0)
                        {
                            Interlocked.Increment(ref _dropped);
                            continue;
                        }
                    }
                    var category = Category(entry.Tag);
                    if (!batches.TryGetValue(category, out var text)) batches[category] = text = new StringBuilder();
                    text.Append(line);
                    sinceTrim += bytes;
                }
                backlog = count == QueueCapacity && Queue.Reader.TryPeek(out _);
                var dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped > 0)
                {
                    if (!batches.TryGetValue("app", out var app)) batches["app"] = app = new StringBuilder();
                    app.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                        .Append(" [log] dropped ").Append(dropped).Append(" entries\n");
                }
                foreach (var (category, text) in batches)
                {
                    try
                    {
                        var path = System.IO.Path.Combine(SessionDirectory, category + ".log");
                        if (File.Exists(path) && new FileInfo(path).Length >= MaxBytes)
                            File.Move(path, path + ".1", true);
                        await File.AppendAllTextAsync(path, text.ToString(), Encoding.UTF8);
                    }
                    catch (IOException ex) { System.Diagnostics.Trace.WriteLine($"Diagnostic log failed: {ex.Message}"); }
                    catch (UnauthorizedAccessException ex) { System.Diagnostics.Trace.WriteLine($"Diagnostic log failed: {ex.Message}"); }
                }
                foreach (var completion in completions) completion.TrySetResult();
                if (sinceTrim >= MaxBytes && trim.IsCompleted)
                {
                    sinceTrim = 0;
                    trim = Task.Run(TrimHistory);
                }
            }
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Diagnostic log failed: {ex.Message}"); }
    }

    private static string Sanitize(string value) => SecretsRegex().Replace(value, m =>
    {
        if (m.Groups[1].Success) return m.Groups[1].Value + "[redacted]";
        if (m.Groups[2].Success) return m.Groups[2].Value + " [redacted]";
        if (m.Groups[3].Success) return m.Groups[3].Value + "[redacted]";
        if (m.Groups[5].Success) return m.Groups[5].Value + "[redacted]";
        return "[redacted]";
    }).Replace("\r", "\\r").Replace("\n", "\\n");

    private static string Category(string tag) => tag.ToLowerInvariant() switch
    {
        "chatgpt" or "account" or "proxy" or "updatecheck" or "provider" => "network",
        "pi-work" or "pi-runtime" or "pi-byok" or "pi-sidecar" or "mcp" or "agentrelay" or "remotework"
            or "codex" or "claude" or "deepseek" or "antigravity" or "external" or "dispatch" or "approval" => "agent",
        "attachments" or "memory" or "sync" => "storage",
        "avalonia" or "rendering" or "canvas" or "images" or "selection" => "ui",
        "slides" => "slides",
        "performance" => "performance",
        _ => "app"
    };

    private sealed record Entry(DateTime Time, string Tag, string Message, TaskCompletionSource? Completion, bool Priority = false);
}
