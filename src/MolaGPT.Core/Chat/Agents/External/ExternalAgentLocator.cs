using System.Diagnostics;
using System.Text;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>Finds and starts the agents' command-line programs.</summary>
internal static class ExternalAgentLocator
{
    public static string? Find(ExternalAgentKind kind)
    {
        var name = kind == ExternalAgentKind.ClaudeCode ? "claude" : "codex";
        return SearchFolders(kind).Select(folder => FindIn(folder, name)).FirstOrDefault(path => path is not null);
    }

    private static string? FindIn(string folder, string name)
    {
        try
        {
            // An npm install puts name (a shell script), name.cmd and name.ps1 side by
            // side; only the .cmd of those can be started as a process.
            string[] extensions = OperatingSystem.IsWindows() ? [".exe", ".cmd"] : [""];
            return extensions.Select(ext => Path.Combine(folder, name + ext)).FirstOrDefault(File.Exists);
        }
        catch (ArgumentException) { return null; }
    }

    private static IEnumerable<string> SearchFolders(ExternalAgentKind kind)
    {
        foreach (var folder in Split(Environment.GetEnvironmentVariable("PATH"))) yield return folder;
        if (!OperatingSystem.IsWindows()) yield break;

        // PATH as it is now, not as it was when MolaGPT started: an agent installed
        // since then is found without restarting.
        foreach (var target in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            foreach (var folder in Split(Environment.GetEnvironmentVariable("PATH", target)))
                yield return folder;

        // The official installers' folders; neither depends on PATH having been set.
        yield return kind == ExternalAgentKind.ClaudeCode
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenAI", "Codex", "bin");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm");
    }

    private static string[] Split(string? path) =>
        (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static ProcessStartInfo StartInfo(string executable, string? workingDirectory, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // Without a BOM: one before the first line breaks JSON parsing on the other side.
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (workingDirectory is not null) info.WorkingDirectory = workingDirectory;
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        // Set when MolaGPT itself was started from a Claude Code terminal; the agent
        // would take itself for a nested run.
        info.Environment.TryGetValue("NO_PROXY", out var bypass);
        if (!(bypass ?? "").Split(',', StringSplitOptions.TrimEntries).Contains("127.0.0.1"))
            info.Environment["NO_PROXY"] = string.IsNullOrWhiteSpace(bypass) ? "127.0.0.1" : bypass + ",127.0.0.1";
        info.Environment.Remove("CLAUDECODE");
        info.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");
        return info;
    }

    /// <summary>Run a short command and return its exit code and output.</summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(string executable, CancellationToken ct, params string[] arguments)
    {
        using var process = Process.Start(StartInfo(executable, null, arguments))
            ?? throw new ExternalAgentException($"无法启动 {Path.GetFileName(executable)}。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false) + await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            ct.ThrowIfCancellationRequested();
            throw new ExternalAgentException($"{Path.GetFileName(executable)} 没有响应。");
        }
    }
}
