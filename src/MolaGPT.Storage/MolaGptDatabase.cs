using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace MolaGPT.Storage;

/// <summary>
/// Lightweight SQLite database wrapper. Owns the connection string and
/// applies <c>Migrations/*.sql</c> embedded resources at startup.
///
/// Default path: %LocalAppData%\\MolaGPT\\molagpt.db
/// </summary>
public sealed partial class MolaGptDatabase
{
    [GeneratedRegex(
        @"^\s*ALTER\s+TABLE\s+(?<table>[A-Za-z_][A-Za-z0-9_]*)\s+ADD\s+COLUMN\s+(?<column>[A-Za-z_][A-Za-z0-9_]*)\s+[^;]+;",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex AddColumnMigrationRegex();

    private static readonly string[] MigrationResources = typeof(MolaGptDatabase).Assembly
        .GetManifestResourceNames()
        .Where(n => n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static readonly int ExpectedSchemaVersion = ComputeSchemaVersion(
        typeof(MolaGptDatabase).Assembly, MigrationResources);

    private readonly object _schemaGate = new();
    private volatile bool _schemaEnsured;
    private readonly object _settingsGate = new();
    private Dictionary<string, string>? _settingsCache;

    public string ConnectionString { get; }

    public string FilePath { get; }

    public MolaGptDatabase(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) throw new ArgumentException("filePath required", nameof(filePath));
        FilePath = filePath;
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true
        }.ToString();
    }

    public static string DefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MolaGPT", "molagpt.db");

    public void TrimIdleConnections()
    {
        using var connection = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(connection);
    }

    public SqliteConnection Open()
    {
        var conn = new SqliteConnection(ConnectionString);
        conn.Open();
        // synchronous is a per-connection PRAGMA that SQLite resets to FULL on
        // every new connection, so it must be applied here rather than once in
        // EnsureSchema (journal_mode=WAL, by contrast, is persisted in the DB
        // header and survives across connections). NORMAL is durable under WAL:
        // it only risks losing the last commit on OS/power loss, not corruption.
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA synchronous=NORMAL;";
            cmd.ExecuteNonQuery();
        }
        return conn;
    }

    /// <summary>Apply all embedded migration scripts in order. Idempotent.</summary>
    public void EnsureSchema()
    {
        if (_schemaEnsured) return;
        lock (_schemaGate)
        {
            if (_schemaEnsured) return;
            using var conn = Open();
            using (var verCmd = conn.CreateCommand())
            {
                verCmd.CommandText = "PRAGMA user_version;";
                var currentVersion = Convert.ToInt32(verCmd.ExecuteScalar());
                if (currentVersion == ExpectedSchemaVersion)
                {
                    _schemaEnsured = true;
                    return;
                }
            }

            // WAL is a persistent, database-level setting (stored in the file
            // header); setting it once here applies to all future connections and
            // dramatically reduces write contention vs the default rollback journal.
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_mode=WAL;";
                cmd.ExecuteNonQuery();
            }
            var assembly = typeof(MolaGptDatabase).Assembly;
            foreach (var resourceName in MigrationResources)
            {
                using var stream = assembly.GetManifestResourceStream(resourceName)
                    ?? throw new InvalidOperationException($"Missing migration {resourceName}");
                using var reader = new StreamReader(stream);
                var sql = reader.ReadToEnd();

                foreach (Match addColumn in AddColumnMigrationRegex().Matches(sql))
                {
                    var table = addColumn.Groups["table"].Value;
                    var column = addColumn.Groups["column"].Value;
                    if (!ColumnExists(conn, table, column))
                        Execute(conn, addColumn.Value);
                }

                var remainingSql = AddColumnMigrationRegex().Replace(sql, string.Empty);
                Execute(conn, remainingSql);
            }

            Execute(conn, $"PRAGMA user_version = {ExpectedSchemaVersion};");
            lock (_settingsGate) _settingsCache = null;
            _schemaEnsured = true;
        }
    }

    internal void PreloadSettingsCache()
    {
        lock (_settingsGate) EnsureSettingsCacheLocked();
    }

    internal string? GetCachedSetting(string key)
    {
        lock (_settingsGate)
        {
            var cache = EnsureSettingsCacheLocked();
            return cache.TryGetValue(key, out var value) ? value : null;
        }
    }

    internal IReadOnlyList<(string Key, string Value)> GetCachedSettingsByPrefix(string prefix)
    {
        lock (_settingsGate)
        {
            var cache = EnsureSettingsCacheLocked();
            List<(string Key, string Value)>? matches = null;
            foreach (var (key, value) in cache)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                matches ??= [];
                matches.Add((key, value));
            }
            return matches is null ? Array.Empty<(string, string)>() : matches;
        }
    }

    internal void RunWithSettingsLock(Action action)
    {
        lock (_settingsGate) action();
    }

    internal T RunWithSettingsLock<T>(Func<T> action)
    {
        lock (_settingsGate) return action();
    }

    internal void UpdateCachedSettingLocked(string key, string? value)
    {
        Debug.Assert(Monitor.IsEntered(_settingsGate));
        if (_settingsCache is null) return;
        if (value is null) _settingsCache.Remove(key);
        else _settingsCache[key] = value;
    }

    internal void RemoveCachedSettingsByPrefixLocked(string prefix)
    {
        Debug.Assert(Monitor.IsEntered(_settingsGate));
        if (_settingsCache is null) return;
        List<string>? toRemove = null;
        foreach (var key in _settingsCache.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            toRemove ??= [];
            toRemove.Add(key);
        }
        if (toRemove is null) return;
        foreach (var key in toRemove) _settingsCache.Remove(key);
    }

    private Dictionary<string, string> EnsureSettingsCacheLocked()
    {
        if (_settingsCache is not null) return _settingsCache;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM settings;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(0) && !reader.IsDBNull(1))
                map[reader.GetString(0)] = reader.GetString(1);
        }
        _settingsCache = map;
        return map;
    }

    private static int ComputeSchemaVersion(Assembly assembly, IReadOnlyList<string> resourceNames)
    {
        unchecked
        {
            const ulong offsetBasis = 14695981039346656037ul;
            const ulong prime = 1099511628211ul;
            ulong hash = offsetBasis;
            Span<byte> buffer = stackalloc byte[4096];

            foreach (var name in resourceNames)
            {
                foreach (var c in name)
                {
                    hash ^= char.ToLowerInvariant(c);
                    hash *= prime;
                }
                hash ^= 0xfful;
                hash *= prime;

                using var stream = assembly.GetManifestResourceStream(name)
                    ?? throw new InvalidOperationException($"Missing migration {name}");
                int read;
                while ((read = stream.Read(buffer)) > 0)
                {
                    for (var i = 0; i < read; i++)
                    {
                        hash ^= buffer[i];
                        hash *= prime;
                    }
                }
                hash ^= 0xfeul;
                hash *= prime;
            }

            var version = (int)((uint)(hash ^ (hash >> 32)) & 0x7FFFFFFFu);
            return version == 0 ? 1 : version;
        }
    }

    /// <summary>Bytes on disk, including WAL and shared-memory files.</summary>
    public long GetBytesOnDisk()
    {
        long onDisk = 0;
        foreach (var path in new[] { FilePath, FilePath + "-wal", FilePath + "-shm" })
        {
            try { if (File.Exists(path)) onDisk += new FileInfo(path).Length; }
            catch (IOException) { }
        }

        return onDisk;
    }

    /// <summary>
    /// Rewrite the file without its free pages. Takes an exclusive lock for the
    /// duration, so callers pick a moment when nothing is streaming into the
    /// database; a writer that does collide waits on the busy timeout.
    /// </summary>
    public void Compact()
    {
        using var conn = Open();
        Execute(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
        Execute(conn, "VACUUM;");
        Execute(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
    }

    private static bool ColumnExists(SqliteConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            if (string.Equals(rows.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void Execute(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
