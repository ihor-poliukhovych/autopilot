-- additive
-- Whose turn it is among the Claude Code sign-ins (ADR 0074, part 2): one row, the name of the sign-in the last agent
-- run took. The next run takes the one after it in the workspace list. A name that is no longer in the list starts at the
-- first sign-in again. The sign-in of a run is stored on the run's own row in agent_runs (column sign_in, added there
-- like the other result columns), not here.
-- "additive" (first line): run on every open and not recorded in schema_version, so an older running pool keeps working.
CREATE TABLE IF NOT EXISTS claude_sign_in_turn (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    last_name TEXT NOT NULL,
    updated_at TEXT NOT NULL
);
