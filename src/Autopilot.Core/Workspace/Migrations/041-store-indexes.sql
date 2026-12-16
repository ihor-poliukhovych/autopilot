-- The indexes of the tables 039 creates (ADR 0201). They come after 040, which adds the columns an old table lacks.
CREATE INDEX IF NOT EXISTS ix_agent_runs_task ON agent_runs (project_key, task_id, started_at);
CREATE INDEX IF NOT EXISTS ix_agent_runs_pipeline ON agent_runs (pipeline_run_id, started_at);
CREATE INDEX IF NOT EXISTS ix_pipeline_run_events_run ON pipeline_run_events (run_id, id);
CREATE INDEX IF NOT EXISTS ix_prompt_runs_schedule ON prompt_runs (project_key, schedule_id, started_at);
CREATE UNIQUE INDEX IF NOT EXISTS ux_prompt_runs_once ON prompt_runs (project_key, schedule_id, once_key) WHERE once_key IS NOT NULL;
