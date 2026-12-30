using Dapper;
using Microsoft.Data.Sqlite;

namespace MolaGPT.Storage.Repositories;

public sealed class SettingsRepository
{
    private readonly MolaGptDatabase _db;
    public SettingsRepository(MolaGptDatabase db) => _db = db;

    public void Preload() => _db.PreloadSettingsCache();

    public string? Get(string key) => _db.GetCachedSetting(key);

    public void Set(string key, string value)
    {
        _db.RunWithSettingsLock(() =>
        {
            using var conn = _db.Open();
            WriteValue(conn, null, key, value);
            _db.UpdateCachedSettingLocked(key, value);
        });
    }

    public void Remove(string key)
    {
        _db.RunWithSettingsLock(() =>
        {
            using var conn = _db.Open();
            WriteValue(conn, null, key, null);
            _db.UpdateCachedSettingLocked(key, null);
        });
    }

    internal static void WriteValue(SqliteConnection conn, SqliteTransaction? tx, string key, string? value)
    {
        if (value is null)
            conn.Execute("DELETE FROM settings WHERE key = @key", new { key }, tx);
        else
            conn.Execute(
                "INSERT INTO settings (key, value) VALUES (@key, @value) " +
                "ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                new { key, value }, tx);
    }

    public void RemoveByPrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return;
        _db.RunWithSettingsLock(() =>
        {
            using var conn = _db.Open();
            conn.Execute("DELETE FROM settings WHERE key LIKE @pattern ESCAPE '\\'",
                new { pattern = prefix.Replace("%", "\\%").Replace("_", "\\_") + "%" });
            _db.RemoveCachedSettingsByPrefixLocked(prefix);
        });
    }

    /// <summary>All (key, value) pairs whose key starts with <paramref name="prefix"/>.</summary>
    public IReadOnlyList<(string Key, string Value)> GetByPrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return Array.Empty<(string, string)>();
        return _db.GetCachedSettingsByPrefix(prefix);
    }
}

public sealed class ProviderRepository
{
    private const string UpsertSql =
        @"INSERT INTO providers (id, type, name, base_url, api_key_enc, models, enabled, sort_order, purpose, api_path, image_edit_path, image_format, custom_headers, image_chat_path, builtin_search)
          VALUES (@Id, @Type, @Name, @BaseUrl, @ApiKeyEnc, @Models, @Enabled, @SortOrder, @Purpose, @ApiPath, @ImageEditPath, @ImageFormat, @CustomHeaders, @ImageChatPath, @BuiltinSearch)
          ON CONFLICT(id) DO UPDATE SET
            type=excluded.type, name=excluded.name, base_url=excluded.base_url,
            api_key_enc=excluded.api_key_enc, models=excluded.models,
            enabled=excluded.enabled, sort_order=excluded.sort_order, purpose=excluded.purpose,
            api_path=excluded.api_path, image_edit_path=excluded.image_edit_path, image_format=excluded.image_format,
            custom_headers=excluded.custom_headers, image_chat_path=excluded.image_chat_path, builtin_search=excluded.builtin_search";

    private readonly MolaGptDatabase _db;
    public ProviderRepository(MolaGptDatabase db) => _db = db;

    public IReadOnlyList<ProviderRow> List()
    {
        using var conn = _db.Open();
        return conn.Query<ProviderRow>(
            "SELECT id AS Id, type AS Type, name AS Name, base_url AS BaseUrl, " +
            "api_key_enc AS ApiKeyEnc, models AS Models, enabled AS Enabled, sort_order AS SortOrder, " +
            "purpose AS Purpose, api_path AS ApiPath, image_edit_path AS ImageEditPath, image_format AS ImageFormat, " +
            "custom_headers AS CustomHeaders, image_chat_path AS ImageChatPath, builtin_search AS BuiltinSearch " +
            "FROM providers ORDER BY sort_order ASC, name ASC").ToList();
    }

    public void Upsert(ProviderRow row)
    {
        using var conn = _db.Open();
        conn.Execute(UpsertSql, row);
    }

    public void UpsertMany(IReadOnlyList<ProviderRow> rows)
    {
        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        conn.Execute(UpsertSql, rows, tx);
        tx.Commit();
    }

    public void Delete(string id)
    {
        using var conn = _db.Open();
        conn.Execute("DELETE FROM providers WHERE id = @id", new { id });
    }
}
