-- A published task whose pull request conflicts with main is put back in the pool once per main head (ADR 0227).
CREATE TABLE IF NOT EXISTS pool_conflict_requeues (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    main_head    TEXT NOT NULL,
    pull_request TEXT NOT NULL,
    at           TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id)
);
