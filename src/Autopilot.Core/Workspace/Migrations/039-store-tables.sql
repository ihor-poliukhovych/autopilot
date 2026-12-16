-- Every table the stores used to create themselves, and the four tables of the former "-- additive" scripts 032, 033,
-- 034 and 036 (ADR 0201). Each is created in its latest shape; a workspace that already has a table (made by the store
-- of an older build) keeps it and its rows, and migration 040 adds any column that table lacks. The indexes are in 041,
-- after the columns they use exist.

-- PoolStateStore
CREATE TABLE IF NOT EXISTS pool_task_failures (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    failures     INTEGER NOT NULL,
    updated_at   TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id)
);
CREATE TABLE IF NOT EXISTS pool_agent_failures (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    reason       TEXT NOT NULL,
    at           TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id)
);
CREATE TABLE IF NOT EXISTS pool_master_answers (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    answers      INTEGER NOT NULL,
    PRIMARY KEY (project_key, work_item_id)
);
CREATE TABLE IF NOT EXISTS pool_helper_pauses (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    pauses       INTEGER NOT NULL,
    PRIMARY KEY (project_key, work_item_id)
);
CREATE TABLE IF NOT EXISTS pool_master_decisions (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    decided_at   TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS pool_park_reviews (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    extra_used   INTEGER NOT NULL,
    held         INTEGER NOT NULL,
    reviewed_at  TEXT NULL,
    blocked      TEXT NOT NULL,
    done_proven  INTEGER NULL,
    PRIMARY KEY (project_key, work_item_id)
);
CREATE TABLE IF NOT EXISTS pool_put_back_undo (
    project_key TEXT NOT NULL,
    decision_id INTEGER NOT NULL,
    category    TEXT NULL,
    reason      TEXT NOT NULL,
    failures    INTEGER NOT NULL,
    note        TEXT NULL,
    code        TEXT NULL,
    PRIMARY KEY (project_key, decision_id)
);
CREATE TABLE IF NOT EXISTS pool_slot_stops (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    requested_at TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id)
);
CREATE TABLE IF NOT EXISTS pool_last_beat (
    project_key TEXT NOT NULL PRIMARY KEY,
    pid         INTEGER NOT NULL,
    beat_at     TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS pool_stop_notes (
    project_key TEXT NOT NULL,
    pid         INTEGER NOT NULL,
    reason      TEXT NOT NULL,
    at          TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS pool_task_budgets (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    since        TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id)
);
CREATE TABLE IF NOT EXISTS pool_task_waits (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    started_at   TEXT NOT NULL,
    seconds      INTEGER NOT NULL,
    kind         TEXT NULL
);
CREATE TABLE IF NOT EXISTS pool_task_idle (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    kind         TEXT NOT NULL,
    since        TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id)
);
CREATE TABLE IF NOT EXISTS pool_budget_end_undo (
    project_key TEXT NOT NULL,
    decision_id INTEGER NOT NULL,
    outcome     TEXT NOT NULL,
    title       TEXT NULL,
    body        TEXT NULL,
    created     TEXT NOT NULL,
    failures    INTEGER NOT NULL,
    PRIMARY KEY (project_key, decision_id)
);

-- IntegrationService
CREATE TABLE IF NOT EXISTS pool_integration_release (
    project_key       TEXT NOT NULL,
    release           TEXT NOT NULL,
    branch            TEXT NOT NULL,
    base_branch       TEXT NOT NULL,
    created_at        TEXT NOT NULL,
    final_pr_url      TEXT,
    reviewed_head_sha TEXT,
    PRIMARY KEY (project_key, release)
);
CREATE TABLE IF NOT EXISTS pool_integration_carry_pending (
    project_key TEXT NOT NULL,
    branch      TEXT NOT NULL,
    PRIMARY KEY (project_key, branch)
);

-- MasterReviewStore
CREATE TABLE IF NOT EXISTS pool_outside_triage (
    project_key TEXT NOT NULL,
    decision_id INTEGER NOT NULL,
    triage_json TEXT NOT NULL,
    PRIMARY KEY (project_key, decision_id)
);
CREATE TABLE IF NOT EXISTS pool_master_review_notes (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    outcome      TEXT NOT NULL,
    reason       TEXT NOT NULL,
    at           TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id)
);
CREATE TABLE IF NOT EXISTS pool_master_reviews (
    project_key TEXT NOT NULL PRIMARY KEY,
    token       TEXT NOT NULL,
    pid         INTEGER NOT NULL,
    started_at  TEXT NOT NULL,
    updated_at  TEXT NOT NULL,
    ended_at    TEXT NULL,
    total       INTEGER NOT NULL,
    done        INTEGER NOT NULL,
    current_id  TEXT NULL,
    summary     TEXT NULL
);

-- AgentRunStore
CREATE TABLE IF NOT EXISTS agent_runs (
    id                    INTEGER PRIMARY KEY AUTOINCREMENT,
    project_key           TEXT NOT NULL,
    task_id               TEXT NOT NULL,
    pipeline_run_id       TEXT NULL,
    role                  TEXT NOT NULL,
    round                 INTEGER NULL,
    attempt               INTEGER NULL,
    started_at            TEXT NOT NULL,
    ended_at              TEXT NULL,
    succeeded             INTEGER NULL,
    input_tokens          INTEGER NOT NULL DEFAULT 0,
    output_tokens         INTEGER NOT NULL DEFAULT 0,
    cache_read_tokens     INTEGER NOT NULL DEFAULT 0,
    cache_creation_tokens INTEGER NOT NULL DEFAULT 0,
    cost_usd              REAL NULL,
    model                 TEXT NULL,
    error                 TEXT NULL,
    outcome               TEXT NULL,
    details               TEXT NULL,
    usage_reported        INTEGER NULL,
    context_tokens        INTEGER NULL,
    slice                 INTEGER NULL,
    sign_in               TEXT NULL,
    process               TEXT NULL
);

-- PipelineRunStore
CREATE TABLE IF NOT EXISTS pipeline_runs (
    id          TEXT PRIMARY KEY,
    project_key TEXT NOT NULL,
    task_id     TEXT NOT NULL,
    state       TEXT NOT NULL,
    created_at  TEXT NOT NULL,
    updated_at  TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS pipeline_run_events (
    id         INTEGER PRIMARY KEY AUTOINCREMENT,
    run_id     TEXT NOT NULL,
    at         TEXT NOT NULL,
    from_state TEXT NULL,
    to_state   TEXT NOT NULL,
    note       TEXT NULL
);
CREATE TABLE IF NOT EXISTS pipeline_run_leases (
    run_id       TEXT PRIMARY KEY,
    owner        TEXT NOT NULL,
    taken_at     TEXT NOT NULL,
    heartbeat_at TEXT NOT NULL,
    expires_at   TEXT NOT NULL
);

-- PromptSchedules
CREATE TABLE IF NOT EXISTS prompt_schedules (
    project_key         TEXT NOT NULL,
    id                  TEXT NOT NULL,
    name                TEXT NOT NULL,
    prompt              TEXT NOT NULL,
    repeat              TEXT NOT NULL,
    at_time             TEXT NOT NULL,
    run_date            TEXT NULL,
    model               TEXT NULL,
    time_limit_minutes  INTEGER NOT NULL,
    mcp_servers         TEXT NOT NULL,
    extra_write_folders TEXT NOT NULL,
    enabled             INTEGER NOT NULL,
    imported_from       TEXT NULL,
    created_at          TEXT NOT NULL,
    updated_at          TEXT NOT NULL,
    why                 TEXT NULL,
    next_step           TEXT NULL,
    event_kind          TEXT NULL,
    event_label         TEXT NULL,
    ran_at              TEXT NULL,
    kind                TEXT NULL,
    every_minutes       INTEGER NULL,
    event_source        TEXT NULL,
    event_reason        TEXT NULL,
    allowed_commands    TEXT NULL,
    PRIMARY KEY (project_key, id)
);
CREATE TABLE IF NOT EXISTS prompt_runs (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    project_key TEXT NOT NULL,
    schedule_id TEXT NOT NULL,
    started_at  TEXT NOT NULL,
    finished_at TEXT NULL,
    state       TEXT NOT NULL,
    summary     TEXT NULL,
    cost_usd    REAL NULL,
    log_path    TEXT NULL,
    scheduled   INTEGER NOT NULL,
    once_key    TEXT NULL
);

-- GoalCheckStore
CREATE TABLE IF NOT EXISTS task_goal_checks (
    project_key TEXT NOT NULL,
    task_number INTEGER NOT NULL,
    command     TEXT NOT NULL,
    max_rounds  INTEGER NOT NULL,
    max_minutes INTEGER NOT NULL,
    max_spend   TEXT NOT NULL,
    set_by      TEXT NOT NULL,
    set_at      TEXT NOT NULL,
    PRIMARY KEY (project_key, task_number)
);

-- ResearchFolderApprovalStore
CREATE TABLE IF NOT EXISTS research_read_folders (
    project_key TEXT NOT NULL,
    folder      TEXT NOT NULL,
    approved_by TEXT NOT NULL,
    approved_at TEXT NOT NULL,
    PRIMARY KEY (project_key, folder)
);

-- ProjectRegistry
CREATE TABLE IF NOT EXISTS project_aliases (
    alias      TEXT NOT NULL PRIMARY KEY,
    key        TEXT NOT NULL,
    created_at TEXT NOT NULL
);

-- From 032-inbox-signal-dismissals.sql
-- Dismissed task signals of the Inbox (task 830). head: '' when the signal had none. signal_at: when the dismissed
-- signal was written, '' when none was found. The same task, kind and head is one dismissal.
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

-- From 033-claude-sign-in-turn.sql
-- Whose turn it is among the Claude Code sign-ins (ADR 0074, part 2): one row, the name of the sign-in the last agent
-- run took. The next run takes the one after it in the workspace list. A name that is no longer in the list starts at the
-- first sign-in again. The sign-in of a run is stored on the run's own row in agent_runs (column sign_in, added there
-- like the other result columns), not here.
CREATE TABLE IF NOT EXISTS claude_sign_in_turn (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    last_name TEXT NOT NULL,
    updated_at TEXT NOT NULL
);

-- From 034-claude-sign-in-out.sql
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

-- From 036-tracker-iterations.sql
-- The iteration (sprint path) of the tracker item a task copy follows, so the pages can place a kept copy in its
-- release while the tracker cannot be read. One row per project and tracker item.
CREATE TABLE IF NOT EXISTS tracker_iterations (
    project_key TEXT NOT NULL,
    external_id TEXT NOT NULL,
    iteration TEXT NOT NULL,
    PRIMARY KEY (project_key, external_id)
);
