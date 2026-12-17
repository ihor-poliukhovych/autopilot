-- Autopilot mode: what the master left to a person, one row per question, for the weekly counts of the Inbox (ADR 0207).
CREATE TABLE IF NOT EXISTS pool_master_deferrals (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    question     TEXT NOT NULL,
    category     TEXT NOT NULL,
    at           TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id, question)
);
