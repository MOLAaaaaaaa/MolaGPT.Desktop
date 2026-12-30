using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;

namespace MolaGPT.Core.Chat.Agents.External;

/// <summary>Finds and starts the agents' command-line programs.</summary>
internal static class ExternalAgentLocator
{
    public static string? Find(ExternalAgentKind kind)
    {
        var name = ExternalAgents.Info(kind).Command;
        return SearchFolders(kind).Select(folder => FindIn(folder, name)).FirstOrDefault(path => path is not null);
    }

    private static string? FindIn(string folder, string name)
    {
        try
        {
            // An npm install puts name (a shell script), name.cmd and name.ps1 side by
            // side; only the .cmd of those can be started as a process.
            string[] extensions = !OperatingSystem.IsWindows() ? [""] : name == "agy" ? [".exe"] : [".exe", ".cmd"];
            return extensions.Select(ext => Path.Combine(folder, name + ext)).FirstOrDefault(File.Exists);
        }
        catch (ArgumentException) { return null; }
    }

    private static IEnumerable<string> SearchFolders(ExternalAgentKind kind)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (OperatingSystem.IsWindows() && kind == ExternalAgentKind.Antigravity)
            yield return Path.Combine(local, "agy", "bin");
        foreach (var folder in Split(Environment.GetEnvironmentVariable("PATH"))) yield return folder;
        if (!OperatingSystem.IsWindows()) yield break;

        // PATH as it is now, not as it was when MolaGPT started: an agent installed
        // since then is found without restarting.
        foreach (var target in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            foreach (var folder in Split(Environment.GetEnvironmentVariable("PATH", target)))
                yield return folder;

        if (kind == ExternalAgentKind.ClaudeCode)
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        if (kind == ExternalAgentKind.Codex)
            yield return Path.Combine(local, "Programs", "OpenAI", "Codex", "bin");
        if (kind == ExternalAgentKind.DeepSeek)
            yield return Path.Combine(local, "Programs", "DeepSeek Harness", "resources", "runtime", "cli", "bin");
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
        // Only bypass the official npm shim. Keep custom wrappers and standalone installs intact.
        if (OperatingSystem.IsWindows() && Path.GetFileName(executable).Equals("codex.cmd", StringComparison.OrdinalIgnoreCase))
            ConfigureNpmCodex(info);
        if (workingDirectory is not null) info.WorkingDirectory = workingDirectory;
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        // Set when MolaGPT itself was started from a Claude Code terminal; the agent
        // would take itself for a nested run.
        info.Environment.TryGetValue("NO_PROXY", out var bypass);
        if (!(bypass ?? "").Split(',', StringSplitOptions.TrimEntries).Contains("127.0.0.1"))
            info.Environment["NO_PROXY"] = string.IsNullOrWhiteSpace(bypass) ? "127.0.0.1" : bypass + ",127.0.0.1";
        info.Environment.Remove("CLAUDECODE");
        info.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");
        if (Path.GetFileNameWithoutExtension(executable).Equals("agy", StringComparison.OrdinalIgnoreCase))
            info.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
        return info;
    }

    private static void ConfigureNpmCodex(ProcessStartInfo info)
    {
        var platform = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => (Package: "x64", Target: "x86_64"),
            Architecture.Arm64 => (Package: "arm64", Target: "aarch64"),
            _ => default
        };
        if (platform.Package is null) return;
        var root = Path.Combine(Path.GetDirectoryName(info.FileName)!, "node_modules", "@openai", "codex");
        if (!File.Exists(Path.Combine(root, "bin", "codex.js"))) return;
        try
        {
            if (!File.ReadAllText(info.FileName).Contains(@"%dp0%\node_modules\@openai\codex\bin\codex.js", StringComparison.OrdinalIgnoreCase))
                return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        var vendor = Path.Combine(root, "node_modules", "@openai", $"codex-win32-{platform.Package}",
            "vendor", $"{platform.Target}-pc-windows-msvc");
        var binary = Path.Combine(vendor, "bin", "codex.exe");
        if (!File.Exists(binary))
        {
            binary = Path.Combine(vendor, "codex", "codex.exe");
            if (!File.Exists(binary)) return;
            var tools = Path.Combine(vendor, "path");
            if (Directory.Exists(tools))
                info.Environment["PATH"] = info.Environment.TryGetValue("PATH", out var path) && !string.IsNullOrEmpty(path)
                    ? tools + Path.PathSeparator + path
                    : tools;
        }
        info.FileName = binary;
        info.Environment["CODEX_MANAGED_PACKAGE_ROOT"] = Path.GetFullPath(root);
        info.Environment["CODEX_MANAGED_BY_NPM"] = "1";
        foreach (var key in new[] { "CODEX_MANAGED_BY_BUN", "CODEX_MANAGED_BY_PNPM", "CODEX_MANAGED_BY_VITE_PLUS",
                     "OSC7577_TOKEN", "PROGRAM_RESUME_TOKEN" })
            info.Environment.Remove(key);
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
