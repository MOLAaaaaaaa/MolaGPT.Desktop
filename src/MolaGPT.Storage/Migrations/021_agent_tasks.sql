ALTER TABLE conversations ADD COLUMN parent_id TEXT;
ALTER TABLE conversations ADD COLUMN work_dir TEXT;
CREATE INDEX IF NOT EXISTS idx_conversations_parent ON conversations(parent_id);

CREATE TABLE IF NOT EXISTS agent_tasks (
    id           TEXT PRIMARY KEY,
    parent_id    TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
    child_id     TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
    mode         TEXT NOT NULL,
    status       TEXT NOT NULL,
    created_at   INTEGER NOT NULL,
    ended_at     INTEGER,
    delivered_at INTEGER
);
CREATE INDEX IF NOT EXISTS idx_agent_tasks_parent ON agent_tasks(parent_id, delivered_at);
CREATE INDEX IF NOT EXISTS idx_agent_tasks_child ON agent_tasks(child_id, ended_at);

CREATE TRIGGER IF NOT EXISTS detach_agent_children
AFTER UPDATE OF deleted_at ON conversations
WHEN NEW.deleted_at IS NOT NULL AND OLD.deleted_at IS NULL
BEGIN
    UPDATE conversations SET parent_id = NULL WHERE parent_id = NEW.id;
    UPDATE agent_tasks SET status = 'stopped', ended_at = NEW.deleted_at
        WHERE (parent_id = NEW.id OR child_id = NEW.id) AND ended_at IS NULL;
    UPDATE agent_tasks SET delivered_at = NEW.deleted_at
        WHERE (parent_id = NEW.id OR child_id = NEW.id) AND delivered_at IS NULL;
END;
