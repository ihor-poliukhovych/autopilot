-- A person dismissed one Inbox question (#826). The row is keyed by the triage it hid (item_triage_at), so a later
-- triage with a new question shows again. For a tracker item this row is the only record of who and when.
CREATE TABLE IF NOT EXISTS inbox_question_dismissals (
    project_key    TEXT NOT NULL,
    item_id        TEXT NOT NULL,
    item_triage_at TEXT NOT NULL,
    dismissed_by   TEXT NOT NULL,
    dismissed_at   TEXT NOT NULL,
    PRIMARY KEY (project_key, item_id, item_triage_at)
);
