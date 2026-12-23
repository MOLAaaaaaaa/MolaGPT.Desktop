namespace MolaGPT.Core.Chat.Tools.PythonExecution;

/// <summary>
/// The project files a conversation has written, one path per line in its session
/// directory: relative in the project's main folder, full in its other folders. A project folder can hold anything the user has, so
/// what a conversation made there is recorded as it happens and never found by
/// scanning.
/// </summary>
internal static class ProjectFileLog
{
    public const string FileName = ".project-files";
    private static readonly object Sync = new();

    public static void Append(string sessionDirectory, IEnumerable<string> paths)
    {
        // A background run can finish while another one is still writing here.
        lock (Sync)
        {
            var added = paths.Except(Read(sessionDirectory), StringComparer.OrdinalIgnoreCase).ToArray();
            if (added.Length > 0)
                File.AppendAllLines(Path.Combine(sessionDirectory, FileName), added);
        }
    }

    public static IReadOnlyList<string> Read(string sessionDirectory)
    {
        lock (Sync)
        {
            var path = Path.Combine(sessionDirectory, FileName);
            return File.Exists(path)
                ? File.ReadAllLines(path).Where(line => line.Length > 0).ToArray()
                : Array.Empty<string>();
        }
    }
}
