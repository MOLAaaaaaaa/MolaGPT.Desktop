ALTER TABLE agent_tasks ADD COLUMN report_state TEXT NOT NULL DEFAULT 'pending';
ALTER TABLE agent_tasks ADD COLUMN report_group TEXT;
ALTER TABLE agent_tasks ADD COLUMN archived_at INTEGER;
ALTER TABLE agent_tasks ADD COLUMN wait_reason TEXT;
ALTER TABLE agent_tasks ADD COLUMN workspace TEXT;
ALTER TABLE agent_tasks ADD COLUMN model_snapshot TEXT;
ALTER TABLE agent_tasks ADD COLUMN pending_input TEXT;
ALTER TABLE agent_tasks ADD COLUMN resumed_from TEXT;
CREATE UNIQUE INDEX IF NOT EXISTS idx_dispatch_resume ON agent_tasks(resumed_from) WHERE resumed_from IS NOT NULL;
ALTER TABLE agent_tasks ADD COLUMN stalled INTEGER NOT NULL DEFAULT 0;

UPDATE agent_tasks SET report_state = CASE
    WHEN cancelled_at IS NOT NULL THEN 'cancelled'
    WHEN delivered_at = created_at THEN 'manual'
    ELSE 'delivered' END
WHERE report_state='pending' AND (delivered_at IS NOT NULL OR cancelled_at IS NOT NULL);

CREATE INDEX IF NOT EXISTS idx_dispatch_attention ON agent_tasks(parent_id)
WHERE archived_at IS NULL AND (stalled=1 OR report_state IN ('blocked','deferred')
    OR status IN ('failed','interrupted','unknown') OR (ended_at IS NOT NULL AND report_state IN ('sending','pending')));
CREATE INDEX IF NOT EXISTS idx_dispatch_group ON agent_tasks(parent_id,report_group) WHERE ended_at IS NULL;
CREATE INDEX IF NOT EXISTS idx_dispatch_history ON agent_tasks(parent_id,archived_at) WHERE ended_at IS NOT NULL;
