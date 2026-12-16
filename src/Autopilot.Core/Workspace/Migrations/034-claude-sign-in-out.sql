-- The Claude Code sign-ins that are out of the rotation (ADR 0074, part 3): one row per sign-in name.
-- kind 'limit': the subscription's usage limit is reached; until_at is the reset time and the sign-in is back after it.
-- kind 'login': the login was lost; until_at is empty and the sign-in is back only when a person signs in again.
-- A sign-in that is not in the workspace list any more is ignored.
CREATE TABLE IF NOT EXISTS claude_sign_in_out (
    name TEXT PRIMARY KEY,
    kind TEXT NOT NULL,
    until_at TEXT,
    reason TEXT NOT NULL,
    since TEXT NOT NULL
);
