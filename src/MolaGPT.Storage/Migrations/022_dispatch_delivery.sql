ALTER TABLE conversations ADD COLUMN dispatch_ceiling TEXT;
ALTER TABLE agent_tasks ADD COLUMN cancelled_at INTEGER;
ALTER TABLE agent_tasks ADD COLUMN failure TEXT;

-- Existing children inherit the original delegation, never a later message.
UPDATE conversations AS c SET dispatch_ceiling = COALESCE((
    SELECT mode FROM agent_tasks
    WHERE parent_id = c.parent_id AND child_id = c.id
    ORDER BY rowid LIMIT 1
), 'Approval')
WHERE c.parent_id IS NOT NULL AND c.dispatch_ceiling IS NULL;

CREATE INDEX IF NOT EXISTS idx_agent_tasks_active ON agent_tasks(parent_id) WHERE ended_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_agent_tasks_recent ON agent_tasks(parent_id, created_at DESC);
