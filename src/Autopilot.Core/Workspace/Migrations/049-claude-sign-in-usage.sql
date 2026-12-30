-- The last usage reading of each Claude Code sign-in, shared by every pool of the workspace: one row per sign-in name.
-- Percents are of the 5-hour session and of the week, as Claude Code reports them; an empty one was not in the answer.
-- read_at is when Claude Code took the reading, which can be long before it was asked: the age of a reading is counted from it.
-- checked_at is when Autopilot last asked, also when the answer could not be read; error then says why and the last good
-- reading stays. A sign-in that is not in the workspace list any more is ignored.
CREATE TABLE IF NOT EXISTS claude_sign_in_usage (
    name TEXT PRIMARY KEY,
    session_percent REAL,
    session_resets_at TEXT,
    week_percent REAL,
    week_resets_at TEXT,
    read_at TEXT,
    checked_at TEXT NOT NULL,
    error TEXT
);
