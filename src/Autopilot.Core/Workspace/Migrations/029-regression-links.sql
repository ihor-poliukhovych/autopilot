-- Regression links (task 681): a record that a task merged into the integration branch was followed by a sign of
-- trouble within 14 days. It only records; trust levels, gates and re-checks do not read it.
-- kind: merge-undone, verify-failed, reopened or bug-task. source: what raised it (the bug task number), '' when none.
-- The same task, kind and source is one link.
CREATE TABLE IF NOT EXISTS regression_links (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    project_key TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    kind TEXT NOT NULL,
    source TEXT NOT NULL DEFAULT '',
    recorded_at TEXT NOT NULL,
    UNIQUE (project_key, work_item_id, kind, source)
);
