using System.Text.Json;

namespace MolaGPT.Core.Chat.Tools.ComputerUse;

/// <summary>
/// Metadata-only activity log for Computer Use actions.
/// Never records typed text, screenshots, or accessibility trees — only timestamp,
/// action name, target app label, success status, and short error/approval note.
/// </summary>
public sealed class ComputerUseActivityLog
{
    public const int Capacity = 200;

    private readonly object _gate = new();
    private readonly LinkedList<ComputerUseActivityEntry> _entries = new();
    private readonly Action<string>? _save;

    public event EventHandler<ComputerUseActivityEntry>? Recorded;

    public ComputerUseActivityLog(Func<string?>? load = null, Action<string>? save = null)
    {
        _save = save;
        if (load?.Invoke() is { Length: > 0 } raw) Restore(raw);
    }

    public IReadOnlyList<ComputerUseActivityEntry> Recent()
    {
        lock (_gate) return _entries.ToArray();
    }

    public void Record(ComputerUseActivityEntry entry)
    {
        lock (_gate)
        {
            _entries.AddFirst(entry);
            while (_entries.Count > Capacity) _entries.RemoveLast();
            Persist();
        }
        Recorded?.Invoke(this, entry);
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            Persist();
        }
        Recorded?.Invoke(this, ComputerUseActivityEntry.Empty);
    }

    private void Persist()
    {
        if (_save is null) return;
        try { _save(JsonSerializer.Serialize(_entries)); }
        catch { /* logging failure must never fail a tool call */ }
    }

    private void Restore(string raw)
    {
        try
        {
            var restored = JsonSerializer.Deserialize<List<ComputerUseActivityEntry>>(raw);
            if (restored is null) return;
            foreach (var entry in restored.Take(Capacity)) _entries.AddLast(entry);
        }
        catch (JsonException)
        {
            // Corrupted history should not break settings UI.
        }
    }
}

public sealed record ComputerUseActivityEntry(
    DateTimeOffset At,
    string Action,
    string? App = null,
    bool Success = true,
    string? Note = null)
{
    public static readonly ComputerUseActivityEntry Empty = new(default, string.Empty);
}
