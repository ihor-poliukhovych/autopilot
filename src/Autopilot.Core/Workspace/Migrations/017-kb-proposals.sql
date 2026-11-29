-- Knowledge base change proposals (never applied to files here) and a record of rejected ones.
CREATE TABLE IF NOT EXISTS kb_proposals (
    id               INTEGER PRIMARY KEY AUTOINCREMENT,
    project_key      TEXT NOT NULL,
    kind             TEXT NOT NULL,
    target_path      TEXT NOT NULL,
    content          TEXT NOT NULL DEFAULT '',
    reason           TEXT NOT NULL DEFAULT '',
    source_task_ids  TEXT NOT NULL,
    status           TEXT NOT NULL DEFAULT 'pending',
    fingerprint      TEXT NOT NULL,
    content_hash     TEXT NOT NULL,
    created_at      TEXT NOT NULL,
    decided_at       TEXT NULL
);
CREATE INDEX IF NOT EXISTS ix_kb_proposals_project ON kb_proposals (project_key, status);
CREATE TABLE IF NOT EXISTS kb_rejected_proposals (
    project_key      TEXT NOT NULL,
    fingerprint      TEXT NOT NULL,
    kind             TEXT NOT NULL,
    target_path      TEXT NOT NULL,
    content_hash     TEXT NOT NULL,
    rejected_at      TEXT NOT NULL,
    PRIMARY KEY (project_key, fingerprint)
);
