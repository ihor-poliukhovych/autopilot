-- Refresh and "Edit and accept" of a knowledge base proposal (#835). Older rows read back with no base commit,
-- revision 1 and not edited. kb_proposal_history keeps every refresh and edited accept: the content before a refresh
-- (event 'refresh', outcome 'merged'), a refresh that ended in a conflict (outcome 'conflict') and the text of an
-- edited accept (event 'edit-accept').
ALTER TABLE kb_proposals ADD COLUMN base_commit TEXT NOT NULL DEFAULT '';
ALTER TABLE kb_proposals ADD COLUMN revision INTEGER NOT NULL DEFAULT 1;
ALTER TABLE kb_proposals ADD COLUMN edited INTEGER NOT NULL DEFAULT 0;
CREATE TABLE IF NOT EXISTS kb_proposal_history (
    id          INTEGER PRIMARY KEY AUTOINCREMENT,
    project_key TEXT NOT NULL,
    proposal_id INTEGER NOT NULL,
    revision    INTEGER NOT NULL,
    event       TEXT NOT NULL,
    outcome     TEXT NOT NULL DEFAULT '',
    content     TEXT NOT NULL DEFAULT '',
    base_commit TEXT NOT NULL DEFAULT '',
    at          TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_kb_proposal_history ON kb_proposal_history (project_key, proposal_id);
