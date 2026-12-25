-- The heads the pool pushed to a task branch (the publisher and the in-place update), and the tasks a person took out of the pool (ADR 0269).
CREATE TABLE IF NOT EXISTS pool_pushed_heads (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    branch       TEXT NOT NULL,
    head         TEXT NOT NULL,
    at           TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id, branch, head)
);

CREATE TABLE IF NOT EXISTS pool_person_removals (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    at           TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id)
);
