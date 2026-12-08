-- additive
-- Dismissed task signals of the Inbox (task 830). head: '' when the signal had none. signal_at: when the dismissed
-- signal was written, '' when none was found. The same task, kind and head is one dismissal.
-- "additive" (first line): run on every open and not recorded in schema_version, so the version stays and an older
-- running pool keeps working after a UI-only deploy. Such a script must be safe to run again.
CREATE TABLE IF NOT EXISTS inbox_signal_dismissals (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    project_key TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    kind TEXT NOT NULL,
    head TEXT NOT NULL DEFAULT '',
    signal_at TEXT NOT NULL DEFAULT '',
    dismissed_at TEXT NOT NULL,
    UNIQUE (project_key, work_item_id, kind, head)
);
