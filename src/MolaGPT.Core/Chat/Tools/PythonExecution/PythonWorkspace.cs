namespace MolaGPT.Core.Chat.Tools.PythonExecution;

/// <summary>
/// Where one run works. The session directory is the app's own: scripts, logs,
/// packages, caches and uploads. The project folders are the user's; when the
/// conversation belongs to a project the first of them is the current directory,
/// and nothing of the app's goes into any.
/// </summary>
internal sealed record PythonWorkspace(string SessionDirectory, IReadOnlyList<string>? ProjectFolders)
{
    public string? ProjectRoot => ProjectFolders?[0];
    public string WorkingDirectory => ProjectRoot ?? SessionDirectory;
}
