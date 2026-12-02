-- The project a pool run event belongs to. Nullable and additive: events written before this migration are
-- filled from pool_run_history by run_id; events of runs with no history row keep NULL and a project-scoped read hides them.
ALTER TABLE pool_run_events ADD COLUMN project_key TEXT NULL;
UPDATE pool_run_events SET project_key = (SELECT h.project_key FROM pool_run_history h WHERE h.run_id = pool_run_events.run_id);
CREATE INDEX IF NOT EXISTS ix_pool_run_events_project ON pool_run_events (project_key, id);
