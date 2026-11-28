-- One row per finished pool run, kept for good (nothing deletes or updates a row after it is written).
-- end_state is done, stopped, paused or failed. report is the POOL-REPORT.md text of that run.
CREATE TABLE IF NOT EXISTS pool_run_history (
    run_id            TEXT NOT NULL PRIMARY KEY,
    project_key       TEXT NOT NULL,
    started_at        TEXT NOT NULL,
    finished_at       TEXT NOT NULL,
    end_state         TEXT NOT NULL,
    integration_branch TEXT NULL,
    final_pr_url      TEXT NULL,
    done_count        INTEGER NOT NULL,
    rejected_count    INTEGER NOT NULL,
    parked_count      INTEGER NOT NULL,
    needs_human_count INTEGER NOT NULL,
    agent_runs        INTEGER NOT NULL,
    weekly_limit_share REAL NULL,
    report            TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_pool_run_history_project ON pool_run_history (project_key, finished_at);
