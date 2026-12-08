CREATE TABLE IF NOT EXISTS stream_runs (
    run_id TEXT PRIMARY KEY,
    conversation_id TEXT NOT NULL,
    message_id TEXT NOT NULL,
    kind TEXT NOT NULL DEFAULT 'turn',
    model_id TEXT,
    model_label TEXT,
    status TEXT NOT NULL DEFAULT 'streaming',
    cursor INTEGER NOT NULL DEFAULT 0,
    stop_requested INTEGER NOT NULL DEFAULT 0,
    stop_cursor INTEGER,
    content TEXT NOT NULL DEFAULT '',
    thinking TEXT,
    thinking_segments_json TEXT,
    tool_calls_json TEXT,
    sources_json TEXT,
    subagents_json TEXT,
    continue_prefix TEXT,
    started_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_stream_runs_conv ON stream_runs(conversation_id);
