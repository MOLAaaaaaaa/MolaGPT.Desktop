using Dapper;

namespace MolaGPT.Storage.Repositories;

public sealed record StreamRunRow
{
    public string RunId { get; set; } = string.Empty;
    public string ConversationId { get; set; } = string.Empty;
    public string MessageId { get; set; } = string.Empty;
    public string Kind { get; set; } = "turn";
    public string? ModelId { get; set; }
    public string? ModelLabel { get; set; }
    public string Status { get; set; } = "streaming";
    public long Cursor { get; set; }
    public bool StopRequested { get; set; }
    public long? StopCursor { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? Thinking { get; set; }
    public string? ThinkingSegmentsJson { get; set; }
    public string? ToolCallsJson { get; set; }
    public string? SourcesJson { get; set; }
    public string? SubagentsJson { get; set; }
    public string? ContinuePrefix { get; set; }
    public long StartedAt { get; set; }
    public long UpdatedAt { get; set; }

    public StreamRunRow() { }

    public StreamRunRow(
        string RunId,
        string ConversationId,
        string MessageId,
        string Kind,
        string? ModelId,
        string? ModelLabel,
        string Status,
        long Cursor,
        bool StopRequested,
        long? StopCursor,
        string Content,
        string? Thinking,
        string? ThinkingSegmentsJson,
        string? ToolCallsJson,
        string? SourcesJson,
        string? SubagentsJson,
        string? ContinuePrefix,
        long StartedAt,
        long UpdatedAt)
    {
        this.RunId = RunId;
        this.ConversationId = ConversationId;
        this.MessageId = MessageId;
        this.Kind = Kind;
        this.ModelId = ModelId;
        this.ModelLabel = ModelLabel;
        this.Status = Status;
        this.Cursor = Cursor;
        this.StopRequested = StopRequested;
        this.StopCursor = StopCursor;
        this.Content = Content;
        this.Thinking = Thinking;
        this.ThinkingSegmentsJson = ThinkingSegmentsJson;
        this.ToolCallsJson = ToolCallsJson;
        this.SourcesJson = SourcesJson;
        this.SubagentsJson = SubagentsJson;
        this.ContinuePrefix = ContinuePrefix;
        this.StartedAt = StartedAt;
        this.UpdatedAt = UpdatedAt;
    }
}

/// <summary>
/// Persists in-flight official v2 stream checkpoints and explicit stop intents
/// outside the <c>messages</c> table so per-second local progress never trips
/// the <c>cloud_revision_message_update</c> trigger.
/// </summary>
public sealed class StreamRunRepository(MolaGptDatabase db)
{
    private const string SelectColumns = @"
        run_id AS RunId,
        conversation_id AS ConversationId,
        message_id AS MessageId,
        kind AS Kind,
        model_id AS ModelId,
        model_label AS ModelLabel,
        status AS Status,
        cursor AS Cursor,
        stop_requested AS StopRequested,
        stop_cursor AS StopCursor,
        content AS Content,
        thinking AS Thinking,
        thinking_segments_json AS ThinkingSegmentsJson,
        tool_calls_json AS ToolCallsJson,
        sources_json AS SourcesJson,
        subagents_json AS SubagentsJson,
        continue_prefix AS ContinuePrefix,
        started_at AS StartedAt,
        updated_at AS UpdatedAt";

    public void Upsert(StreamRunRow row)
    {
        using var conn = db.Open();
        conn.Execute(@"
            INSERT INTO stream_runs (
                run_id, conversation_id, message_id, kind, model_id, model_label,
                status, cursor, stop_requested, stop_cursor, content, thinking,
                thinking_segments_json, tool_calls_json, sources_json, subagents_json,
                continue_prefix, started_at, updated_at)
            VALUES (
                @RunId, @ConversationId, @MessageId, @Kind, @ModelId, @ModelLabel,
                @Status, @Cursor, @StopRequested, @StopCursor, @Content, @Thinking,
                @ThinkingSegmentsJson, @ToolCallsJson, @SourcesJson, @SubagentsJson,
                @ContinuePrefix, @StartedAt, @UpdatedAt)
            ON CONFLICT(run_id) DO UPDATE SET
                conversation_id = excluded.conversation_id,
                message_id = excluded.message_id,
                kind = excluded.kind,
                model_id = excluded.model_id,
                model_label = excluded.model_label,
                status = excluded.status,
                cursor = excluded.cursor,
                stop_requested = excluded.stop_requested,
                stop_cursor = COALESCE(stream_runs.stop_cursor, excluded.stop_cursor),
                content = excluded.content,
                thinking = excluded.thinking,
                thinking_segments_json = excluded.thinking_segments_json,
                tool_calls_json = excluded.tool_calls_json,
                sources_json = excluded.sources_json,
                subagents_json = excluded.subagents_json,
                continue_prefix = COALESCE(stream_runs.continue_prefix, excluded.continue_prefix),
                updated_at = excluded.updated_at",
            row);
    }

    public void UpdateCheckpoint(
        string runId,
        long cursor,
        string content,
        string? thinking,
        string? thinkingSegmentsJson,
        string? toolCallsJson,
        string? sourcesJson,
        string? subagentsJson,
        long updatedAt)
    {
        using var conn = db.Open();
        conn.Execute(@"
            UPDATE stream_runs
            SET cursor = MAX(cursor, @cursor),
                content = @content,
                thinking = @thinking,
                thinking_segments_json = @thinkingSegmentsJson,
                tool_calls_json = @toolCallsJson,
                sources_json = @sourcesJson,
                subagents_json = @subagentsJson,
                updated_at = @updatedAt
            WHERE run_id = @runId",
            new
            {
                runId,
                cursor,
                content,
                thinking,
                thinkingSegmentsJson,
                toolCallsJson,
                sourcesJson,
                subagentsJson,
                updatedAt
            });
    }

    public void MarkStopRequested(string runId, long? stopCursor, long updatedAt)
    {
        using var conn = db.Open();
        conn.Execute(@"
            UPDATE stream_runs
            SET status = 'stopping',
                stop_requested = 1,
                stop_cursor = COALESCE(stop_cursor, @stopCursor),
                updated_at = @updatedAt
            WHERE run_id = @runId",
            new { runId, stopCursor, updatedAt });
    }

    public StreamRunRow? Get(string runId)
    {
        using var conn = db.Open();
        return conn.QuerySingleOrDefault<StreamRunRow>(
            $"SELECT {SelectColumns} FROM stream_runs WHERE run_id = @runId",
            new { runId });
    }

    public StreamRunRow? GetLatestByConversation(string conversationId)
    {
        using var conn = db.Open();
        return conn.QueryFirstOrDefault<StreamRunRow>(
            $"SELECT {SelectColumns} FROM stream_runs WHERE conversation_id = @conversationId ORDER BY started_at DESC LIMIT 1",
            new { conversationId });
    }

    public IReadOnlyList<StreamRunRow> ListAll()
    {
        using var conn = db.Open();
        return conn.Query<StreamRunRow>(
            $"SELECT {SelectColumns} FROM stream_runs ORDER BY started_at ASC").AsList();
    }

    public void Delete(string runId)
    {
        using var conn = db.Open();
        conn.Execute("DELETE FROM stream_runs WHERE run_id = @runId", new { runId });
    }

    public void DeleteByConversation(string conversationId)
    {
        using var conn = db.Open();
        conn.Execute("DELETE FROM stream_runs WHERE conversation_id = @conversationId", new { conversationId });
    }

    public void DeleteAll()
    {
        using var conn = db.Open();
        conn.Execute("DELETE FROM stream_runs");
    }
}
