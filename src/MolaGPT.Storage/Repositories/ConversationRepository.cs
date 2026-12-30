using Dapper;
using Microsoft.Data.Sqlite;
using MolaGPT.Core.Chat;
using MolaGPT.Core.Chat.Agents.External;

namespace MolaGPT.Storage.Repositories;

public sealed partial class ConversationRepository
{
    private const string SelectColumns =
        "id AS Id, title AS Title, model_id AS ModelId, provider_id AS ProviderId, " +
        "created_at AS CreatedAt, updated_at AS UpdatedAt, pinned AS Pinned, deleted_at AS DeletedAt, " +
        "system_prompt AS SystemPrompt, persona_id AS PersonaId, system_prompt_mode AS SystemPromptMode, " +
        "role_context_json AS RoleContextJson, active_timeline_id AS ActiveTimelineId, project_id AS ProjectId, parent_id AS ParentId, work_dir AS WorkDir, dispatch_ceiling AS DispatchCeiling";

    private readonly MolaGptDatabase _db;
    public ConversationRepository(MolaGptDatabase db) => _db = db;

    /// <summary>A conversation's row changed: title, model, deletion or which branch
    /// is active. Raised on the writing thread, after the write is committed.</summary>
    public event Action<string>? ConversationChanged;

    /// <summary>The active branch of a conversation changed, so its message path did.</summary>
    public event Action<string>? TimelineChanged;

    public event Action<string>? Deleting;

    public IReadOnlyList<ConversationRow> ListActive()
    {
        using var conn = _db.Open();
        return conn.Query<ConversationRow>(
            $"SELECT {SelectColumns} FROM conversations " +
            "WHERE deleted_at IS NULL ORDER BY pinned DESC, updated_at DESC")
            .ToList();
    }

    // Sidebar refreshes never need system prompts, role JSON or timeline state.
    public IReadOnlyList<ConversationRow> ListSidebar()
    {
        using var conn = _db.Open();
        return conn.Query<ConversationRow>(
            "SELECT id AS Id, title AS Title, provider_id AS ProviderId, updated_at AS UpdatedAt, " +
            "pinned AS Pinned, persona_id AS PersonaId, project_id AS ProjectId, parent_id AS ParentId, work_dir AS WorkDir FROM conversations " +
            "WHERE deleted_at IS NULL ORDER BY pinned DESC, updated_at DESC, id").AsList();
    }

    // A delegated conversation requires access to its own provider and its original
    // parent, even when that parent is outside the page or the selected provider.
    private static string VisibilityFilter(SqliteConnection conn, Func<string?, bool>? allowed)
    {
        if (allowed is null) return "";
        conn.CreateFunction("conversation_visible", allowed);
        return """
             AND conversation_visible(c.provider_id)
             AND (c.parent_id IS NULL OR EXISTS (
                 SELECT 1 FROM conversations p WHERE p.id=c.parent_id AND p.deleted_at IS NULL
                     AND conversation_visible(p.provider_id)))
            """;
    }

    public IReadOnlyList<ConversationRow> ListRecentForProviders(string[] providerIds, int limit, Func<string?, bool>? allowed = null)
    {
        if (providerIds.Length == 0 || limit <= 0) return [];
        using var conn = _db.Open();
        return conn.Query<ConversationRow>(
            "SELECT id AS Id, title AS Title, provider_id AS ProviderId, model_id AS ModelId, " +
            "updated_at AS UpdatedAt, project_id AS ProjectId, parent_id AS ParentId, work_dir AS WorkDir FROM conversations c " +
            "WHERE deleted_at IS NULL AND provider_id IN @providerIds " + VisibilityFilter(conn, allowed) +
            " ORDER BY updated_at DESC, pinned DESC LIMIT @limit", new { providerIds, limit }).AsList();
    }

    public Dictionary<string, string> ListActivePersonaAssignments()
    {
        using var conn = _db.Open();
        return conn.Query<(string Id, string PersonaId)>(
            "SELECT id, persona_id FROM conversations WHERE deleted_at IS NULL AND persona_id IS NOT NULL")
            .ToDictionary(row => row.Id, row => row.PersonaId, StringComparer.Ordinal);
    }

    public Dictionary<string, string> FindByMessageContent(string query, CancellationToken cancellationToken = default)
    {
        var needle = query.Trim();
        if (needle.Length == 0) return new Dictionary<string, string>(StringComparer.Ordinal);

        cancellationToken.ThrowIfCancellationRequested();
        using var conn = _db.Open();
        // Interrupt superseded scans inside SQLite; only short excerpts enter .NET.
        SQLitePCL.raw.sqlite3_progress_handler(conn.Handle, 1000,
            _ => cancellationToken.IsCancellationRequested ? 1 : 0, null);
        try
        {
            var pattern = "%" + needle.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            var snippetLength = Math.Max(120, needle.Length + 8);
            return conn.Query<(string Id, int Position, int ContentLength, string Snippet)>(
                @"SELECT c.id, instr(lower(m.content), lower(@needle)), length(m.content),
                         substr(m.content, max(1, instr(lower(m.content), lower(@needle)) - 8), @snippetLength)
                  FROM conversations c
                  JOIN messages m ON m.rowid = (
                    SELECT hit.rowid FROM messages hit
                    WHERE hit.conversation_id = c.id AND hit.role IN ('user', 'assistant')
                      AND hit.content LIKE @pattern ESCAPE '\' LIMIT 1
                  ) WHERE c.deleted_at IS NULL", new { pattern, needle, snippetLength })
                .ToDictionary(hit => hit.Id, hit =>
                    (hit.Position > 9 ? "…" : string.Empty)
                    + hit.Snippet.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ')
                    + (Math.Max(1, hit.Position - 8) - 1 + snippetLength < hit.ContentLength ? "…" : string.Empty),
                    StringComparer.Ordinal);
        }
        catch (SqliteException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        finally
        {
            // Connections are pooled, so the callback must not outlive this search.
            SQLitePCL.raw.sqlite3_progress_handler(conn.Handle, 0, null, null);
        }
    }

    /// <summary>Every row, soft-deleted ones included.</summary>
    public IReadOnlyList<ConversationRow> ListAll()
    {
        using var conn = _db.Open();
        return conn.Query<ConversationRow>($"SELECT {SelectColumns} FROM conversations").ToList();
    }

    /// <summary>
    /// Remove soft-deleted conversations for good: the row, its messages and
    /// timelines (by cascade), and what the cascade cannot reach — their entries
    /// in the search index and the memory candidates extracted from them.
    ///
    /// Only rows still soft-deleted and deleted before <paramref name="deletedBeforeMs"/>
    /// go, re-checked inside the transaction, so an undo that lands between the
    /// caller's listing and this call wins. Returns the ids actually removed.
    /// </summary>
    public IReadOnlyList<string> PurgeDeleted(IReadOnlyList<string> ids, long deletedBeforeMs,
        IReadOnlySet<string> confirmedCloudDeletes)
    {
        var removed = new List<string>();
        if (ids.Count == 0) return removed;

        using var conn = _db.Open();
        foreach (var chunk in ids.Distinct(StringComparer.Ordinal).Chunk(400))
        {
            using var tx = conn.BeginTransaction();
            var eligible = conn.Query<string>(
                @"SELECT id FROM conversations WHERE id IN @chunk AND deleted_at IS NOT NULL AND deleted_at < @t
                  AND (id NOT IN @cloudIds OR cloud_pending = 0)",
                new { chunk, t = deletedBeforeMs, cloudIds = chunk.Where(confirmedCloudDeletes.Contains).ToArray() }, tx)
                .ToArray();
            if (eligible.Length > 0)
            {
                conn.Execute(
                    @"DELETE FROM message_fts WHERE message_id IN
                        (SELECT id FROM messages WHERE conversation_id IN @eligible)",
                    new { eligible }, tx);
                conn.Execute("DELETE FROM memory_candidates WHERE conversation_id IN @eligible", new { eligible }, tx);
                conn.Execute("DELETE FROM conversations WHERE id IN @eligible", new { eligible }, tx);
            }
            tx.Commit();
            removed.AddRange(eligible);
        }

        foreach (var id in removed) ConversationChanged?.Invoke(id);
        return removed;
    }

    public ConversationRow? Get(string id)
    {
        using var conn = _db.Open();
        return conn.QueryFirstOrDefault<ConversationRow>(
            $"SELECT {SelectColumns} FROM conversations WHERE id = @id", new { id });
    }

    public int CountRoleReference(string id, bool identity)
    {
        using var conn = _db.Open();
        var condition = identity ? "json_extract(role_context_json, '$.userPersonaId') = @id"
            : "EXISTS (SELECT 1 FROM json_each(role_context_json, '$.sharedLorebookIds') WHERE value = @id)";
        return conn.ExecuteScalar<int>($"SELECT COUNT(*) FROM conversations WHERE deleted_at IS NULL AND {condition}", new { id });
    }

    public void Upsert(ConversationRow row)
    {
        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        Upsert(conn, tx, row);
        tx.Commit();
        ConversationChanged?.Invoke(row.Id);
    }

    private static void Upsert(SqliteConnection conn, SqliteTransaction tx, ConversationRow row)
    {
        conn.Execute(
            @"INSERT INTO conversations (id, title, model_id, provider_id, created_at, updated_at, pinned, deleted_at, system_prompt, persona_id, system_prompt_mode, role_context_json, active_timeline_id, project_id, parent_id, work_dir, dispatch_ceiling)
              VALUES (@Id, @Title, @ModelId, @ProviderId, @CreatedAt, @UpdatedAt, @Pinned, @DeletedAt, @SystemPrompt, @PersonaId, @SystemPromptMode, @RoleContextJson, @ActiveTimelineId, @ProjectId, @ParentId, @WorkDir, @DispatchCeiling)
              ON CONFLICT(id) DO UPDATE SET
                title=excluded.title, model_id=excluded.model_id, provider_id=excluded.provider_id,
                updated_at=excluded.updated_at, pinned=excluded.pinned, deleted_at=excluded.deleted_at,
                system_prompt=excluded.system_prompt, persona_id=excluded.persona_id,
                system_prompt_mode=excluded.system_prompt_mode, role_context_json=excluded.role_context_json,
                active_timeline_id=COALESCE(excluded.active_timeline_id, conversations.active_timeline_id)",
            row, tx);

        var timelineId = conn.ExecuteScalar<string?>(
            "SELECT active_timeline_id FROM conversations WHERE id = @id", new { id = row.Id }, tx);
        timelineId ??= row.Id + ":main";
        conn.Execute(
            @"INSERT OR IGNORE INTO conversation_timelines
                (id, conversation_id, leaf_message_id, role_context_json, created_at, updated_at)
              VALUES (@timelineId, @conversationId, NULL, @roleContext, @createdAt, @updatedAt)",
            new
            {
                timelineId,
                conversationId = row.Id,
                roleContext = row.RoleContextJson,
                createdAt = row.CreatedAt,
                updatedAt = row.UpdatedAt
            }, tx);
        conn.Execute(
            @"UPDATE conversations SET active_timeline_id = @timelineId WHERE id = @conversationId;
              UPDATE conversation_timelines
              SET role_context_json = @roleContext, updated_at = @updatedAt
              WHERE id = @timelineId AND conversation_id = @conversationId;",
            new { timelineId, conversationId = row.Id, roleContext = row.RoleContextJson, updatedAt = row.UpdatedAt }, tx);
    }

    public string? GetCloudRevision(string id)
    {
        using var conn = _db.Open();
        return conn.QuerySingleOrDefault<string>(
            "SELECT cloud_revision FROM conversations WHERE id = @id AND lower(provider_id) IN (@chat, @work)",
            new { id, chat = MolaGptProviderIds.Proxy, work = MolaGptProviderIds.LocalTools });
    }

    public IReadOnlyList<CloudConversationVersion> ListCloudVersions(string syncMarkerPrefix) =>
        ReadCloudVersions(syncMarkerPrefix, null);

    public CloudConversationVersion? GetCloudVersion(string id, string syncMarkerPrefix) =>
        ReadCloudVersions(syncMarkerPrefix, id).SingleOrDefault();

    private IReadOnlyList<CloudConversationVersion> ReadCloudVersions(string syncMarkerPrefix, string? id)
    {
        using var conn = _db.Open();
        var filter = id is null ? string.Empty : " AND c.id = @id";
        return conn.Query<ConversationRow, (string Revision, int Pending, string? Timestamp), CloudConversationVersion>(
            $@"SELECT {SelectColumns}, cloud_revision AS Revision, cloud_pending AS Pending, s.value AS Timestamp
               FROM conversations AS c LEFT JOIN settings AS s ON s.key = @syncMarkerPrefix || c.id
               WHERE lower(c.provider_id) IN (@chat, @work){filter}",
            (row, sync) => new CloudConversationVersion(row, sync.Revision, (CloudChanges)sync.Pending, sync.Timestamp),
            new { id, syncMarkerPrefix, chat = MolaGptProviderIds.Proxy, work = MolaGptProviderIds.LocalTools },
            splitOn: "Revision").AsList();
    }

    /// <summary>Apply a cloud snapshot only while the conversation still has the revision read before fetching it.</summary>
    public bool TryApplyCloudSnapshot(string id, string? revision, ConversationRow? row,
        IEnumerable<MessageRow>? messages, IReadOnlyDictionary<string, string?> settings, CancellationToken ct,
        CloudChanges? changes = null, MessageRow? recoveredMessage = null)
    {
        ct.ThrowIfCancellationRequested();
        bool ApplyCore()
        {
            using var conn = _db.Open();
            using var tx = conn.BeginTransaction();
            var current = conn.QuerySingleOrDefault<(string? ProviderId, string? Revision)>(
                "SELECT COALESCE(provider_id, ''), cloud_revision FROM conversations WHERE id = @id", new { id }, tx);
            if (current.ProviderId is not null
                ? !MolaGptProviderIds.IsMolaGptAccount(current.ProviderId) || current.Revision != revision
                : revision is not null || row is null)
                return false;

            if (row is not null)
            {
                if (row.Id != id || !MolaGptProviderIds.IsMolaGptAccount(row.ProviderId))
                    throw new InvalidDataException("云端快照的会话标识不匹配。");
                Upsert(conn, tx, row);
            }
            if (messages is not null)
            {
                // A cloud body contains one timeline. Keep local sibling timelines intact.
                if (conn.ExecuteScalar<int>(
                        "SELECT COUNT(*) FROM conversation_timelines WHERE conversation_id = @id", new { id }, tx) > 1)
                    return false;
                MessageRepository.ReplaceConversationMessages(conn, tx, id, messages);
            }
            if (recoveredMessage is not null && (recoveredMessage.ConversationId != id || conn.Execute(
                    @"UPDATE messages SET content = @Content, meta = @Meta
                      WHERE id = @Id AND conversation_id = @ConversationId AND role = 'assistant'
                      AND EXISTS (SELECT 1 FROM conversations WHERE id = @ConversationId AND deleted_at IS NULL)",
                    recoveredMessage, tx) != 1))
                return false;
            if (changes is { } pending)
                conn.Execute("UPDATE conversations SET cloud_pending = @pending WHERE id = @id AND cloud_pending IS NOT @pending",
                    new { id, pending = (int)pending }, tx);
            foreach (var (key, value) in settings)
                SettingsRepository.WriteValue(conn, tx, key, value);
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            foreach (var (key, value) in settings)
                _db.UpdateCachedSettingLocked(key, value);
            return true;
        }

        var applied = settings.Count > 0
            ? _db.RunWithSettingsLock(ApplyCore)
            : ApplyCore();
        if (applied && row is not null) ConversationChanged?.Invoke(id);
        return applied;
    }

    public void SoftDelete(string id, long timestampMs)
    {
        Deleting?.Invoke(id);
        using var conn = _db.Open();
        conn.Execute("UPDATE conversations SET deleted_at = @t WHERE id = @id", new { id, t = timestampMs });
        ConversationChanged?.Invoke(id);
    }

    public void CreateWithMessages(ConversationRow row, IReadOnlyList<MessageRow> messages, string? agentSessionId = null)
    {
        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        // Desktop and phone can finish loading the same history before either has saved it.
        if (agentSessionId is not null && conn.ExecuteScalar<bool>(
            @"SELECT EXISTS (SELECT 1 FROM conversations
                WHERE deleted_at IS NULL AND provider_id = @ProviderId
                  AND json_extract(role_context_json, '$.agent.sessionId') = @agentSessionId)",
            new { row.ProviderId, agentSessionId }, tx))
            throw new ExternalAgentException("该会话已在其他对话中接续。");
        var timelineId = row.ActiveTimelineId ?? row.Id + ":main";
        conn.Execute(
            @"INSERT INTO conversations (id, title, model_id, provider_id, created_at, updated_at,
                pinned, deleted_at, system_prompt, persona_id, system_prompt_mode, role_context_json, active_timeline_id, project_id, parent_id, work_dir)
              VALUES (@Id, @Title, @ModelId, @ProviderId, @CreatedAt, @UpdatedAt,
                @Pinned, @DeletedAt, @SystemPrompt, @PersonaId, @SystemPromptMode, @RoleContextJson, @timelineId, @ProjectId, @ParentId, @WorkDir)",
            new
            {
                row.Id, row.Title, row.ModelId, row.ProviderId, row.CreatedAt, row.UpdatedAt,
                row.Pinned, row.DeletedAt, row.SystemPrompt, row.PersonaId, row.SystemPromptMode,
                row.RoleContextJson, timelineId, row.ProjectId, row.ParentId, row.WorkDir
            }, tx);

        string? parentId = null;
        var normalized = new List<MessageRow>(messages.Count);
        foreach (var message in messages)
        {
            var item = message with { ParentId = message.ParentId ?? parentId };
            normalized.Add(item);
            parentId = item.Id;
        }
        conn.Execute(
            @"INSERT INTO messages (id, conversation_id, role, content, meta, created_at, parent_id)
              VALUES (@Id, @ConversationId, @Role, @Content, @Meta, @CreatedAt, @ParentId)", normalized, tx);
        conn.Execute(
            @"INSERT INTO conversation_timelines
                (id, conversation_id, leaf_message_id, role_context_json, created_at, updated_at)
              VALUES (@timelineId, @conversationId, @leafMessageId, @roleContext, @createdAt, @updatedAt)",
            new
            {
                timelineId,
                conversationId = row.Id,
                leafMessageId = normalized.LastOrDefault()?.Id,
                roleContext = row.RoleContextJson,
                createdAt = row.CreatedAt,
                updatedAt = row.UpdatedAt
            }, tx);
        tx.Commit();
    }

    public IReadOnlyList<ConversationTimelineRow> ListTimelines(string conversationId)
    {
        using var conn = _db.Open();
        return conn.Query<ConversationTimelineRow>(
            @"SELECT id AS Id, conversation_id AS ConversationId, leaf_message_id AS LeafMessageId,
                     role_context_json AS RoleContextJson, created_at AS CreatedAt, updated_at AS UpdatedAt
              FROM conversation_timelines
              WHERE conversation_id = @conversationId
              ORDER BY updated_at DESC, rowid DESC",
            new { conversationId }).ToList();
    }

    public string CreateTimelineWithMessage(MessageRow message, string roleContext)
    {
        var timelineId = Guid.NewGuid().ToString("N");
        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        conn.Execute(
            @"INSERT INTO messages (id, conversation_id, role, content, meta, created_at, parent_id)
              VALUES (@Id, @ConversationId, @Role, @Content, @Meta, @CreatedAt, @ParentId)", message, tx);
        conn.Execute(
            @"INSERT INTO conversation_timelines
                (id, conversation_id, leaf_message_id, role_context_json, created_at, updated_at)
              VALUES (@timelineId, @conversationId, @leafMessageId, @roleContext, @now, @now)",
            new
            {
                timelineId,
                conversationId = message.ConversationId,
                leafMessageId = message.Id,
                roleContext,
                now = message.CreatedAt
            }, tx);
        var updated = conn.Execute(
            @"UPDATE conversations
              SET active_timeline_id = @timelineId, role_context_json = @roleContext, updated_at = @now
              WHERE id = @conversationId",
            new { timelineId, conversationId = message.ConversationId, roleContext, now = message.CreatedAt }, tx);
        if (updated != 1) throw new InvalidOperationException("找不到当前对话。");
        tx.Commit();
        TimelineChanged?.Invoke(message.ConversationId);
        return timelineId;
    }

    public void SelectTimeline(string conversationId, string timelineId)
    {
        using var conn = _db.Open();
        var updated = conn.Execute(
            @"UPDATE conversations
              SET active_timeline_id = @timelineId,
                   role_context_json = (
                     SELECT role_context_json FROM conversation_timelines
                     WHERE id = @timelineId AND conversation_id = @conversationId)
              WHERE id = @conversationId
                AND EXISTS (
                  SELECT 1 FROM conversation_timelines
                  WHERE id = @timelineId AND conversation_id = @conversationId)",
            new { conversationId, timelineId });
        if (updated != 1) throw new InvalidOperationException("找不到所选时间线。");
        TimelineChanged?.Invoke(conversationId);
    }

    public void Rename(string id, string title, long timestampMs)
    {
        using var conn = _db.Open();
        conn.Execute("UPDATE conversations SET title = @title, updated_at = @t WHERE id = @id",
            new { id, title, t = timestampMs });
        ConversationChanged?.Invoke(id);
    }

    public void SaveThinkingMetadata(string id, string key, string value)
    {
        var saved = _db.RunWithSettingsLock(() =>
        {
            using var conn = _db.Open();
            using var tx = conn.BeginTransaction();
            if (conn.Execute("""
                UPDATE conversations SET cloud_revision = hex(randomblob(16)), cloud_pending = (COALESCE(cloud_pending, 0) & 3) | @thinking
                WHERE id = @id AND provider_id = @provider AND deleted_at IS NULL
                """, new { id, thinking = (int)CloudChanges.Thinking, provider = MolaGptProviderIds.Proxy }, tx) == 0)
                return false;
            SettingsRepository.WriteValue(conn, tx, key, value);
            tx.Commit();
            _db.UpdateCachedSettingLocked(key, value);
            return true;
        });
        if (saved) ConversationChanged?.Invoke(id);
    }

    public bool TouchActive(string id, long timestampMs)
    {
        using var conn = _db.Open();
        if (conn.Execute("UPDATE conversations SET updated_at = MAX(updated_at, @timestampMs) WHERE id = @id AND deleted_at IS NULL",
                new { id, timestampMs }) == 0)
            return false;
        ConversationChanged?.Invoke(id);
        return true;
    }

    public void SoftDeleteMany(IReadOnlyList<string> ids, long timestampMs)
    {
        if (ids.Count == 0) return;
        foreach (var id in ids) Deleting?.Invoke(id);
        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        foreach (var id in ids)
            conn.Execute("UPDATE conversations SET deleted_at = @t WHERE id = @id",
                new { id, t = timestampMs }, tx);
        tx.Commit();
        foreach (var id in ids) ConversationChanged?.Invoke(id);
    }

    /// <summary>
    /// Reverse a soft-delete by clearing the tombstone. Backs the sidebar's
    /// "undo delete" affordance. We only touch <c>deleted_at</c> and leave
    /// <c>updated_at</c> untouched so the row returns to its exact prior
    /// ordering; cloud sync re-learns the active state on its next pass.
    /// </summary>
    public void RestoreMany(IReadOnlyList<string> ids)
    {
        if (ids.Count == 0) return;
        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        foreach (var id in ids)
            conn.Execute("UPDATE conversations SET deleted_at = NULL WHERE id = @id",
                new { id }, tx);
        tx.Commit();
        foreach (var id in ids) ConversationChanged?.Invoke(id);
    }

    /// <summary>
    /// Hard-deletes only the "metadata-only placeholder" conversations of a
    /// provider — active rows (<c>deleted_at IS NULL</c>) that have no rows in
    /// the messages table (i.e. cloud list entries that were never
    /// opened/downloaded locally). Conversations that carry actual local
    /// message content are left untouched.
    ///
    /// This is the logout-cleanup primitive: with cloud sync ON, the empty
    /// placeholders are safe to drop because the server keeps a full backing
    /// copy and re-login repopulates them from <c>full_metadata_list</c>; with
    /// cloud sync OFF (every conversation has local messages, nothing on the
    /// server) it deletes nothing, so no local-only data is lost.
    ///
    /// Soft-deleted placeholders are deliberately preserved: an empty
    /// conversation with <c>deleted_at</c> set is a pending tombstone awaiting
    /// propagation to the server. Hard-deleting it would drop the deletion, so
    /// re-login would resurrect it from the server list.
    ///
    /// Hard delete (not soft) is required so the next login's sync does not
    /// push these ids to the server's delete endpoint.
    /// </summary>
    public IReadOnlyList<string> HardDeleteEmptyByProvider(string providerId)
    {
        const string selectSql =
            "SELECT id FROM conversations c WHERE c.provider_id = @p " +
            "AND c.deleted_at IS NULL " +
            "AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.conversation_id = c.id)";
        using var conn = _db.Open();
        var ids = conn.Query<string>(selectSql, new { p = providerId }).ToList();
        if (ids.Count > 0)
            conn.Execute(
                "DELETE FROM conversations WHERE provider_id = @p " +
                "AND deleted_at IS NULL " +
                "AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.conversation_id = conversations.id)",
                new { p = providerId });
        return ids;
    }

    /// <summary>
    /// Hard-deletes ALL conversations of a provider (and their messages, via
    /// ON DELETE CASCADE), regardless of message content or soft-delete state.
    ///
    /// This is the account-switch primitive: when the locally-bound account
    /// differs from the account now logging in, the previous account's locally
    /// retained MolaGPT conversations must be wiped before the new account's
    /// first sync, otherwise BuildDirtyConversations would upload them to the
    /// new account (cross-account data leak). Unlike the logout cleanup, this
    /// intentionally drops conversations that have local content too, because
    /// they belong to a different account and the new account must start clean.
    /// </summary>
    public IReadOnlyList<string> PurgeAllByProvider(string providerId)
    {
        using var conn = _db.Open();
        var ids = conn.Query<string>(
            "SELECT id FROM conversations WHERE provider_id = @p", new { p = providerId }).ToList();
        if (ids.Count > 0)
            conn.Execute("DELETE FROM conversations WHERE provider_id = @p", new { p = providerId });
        return ids;
    }
}
