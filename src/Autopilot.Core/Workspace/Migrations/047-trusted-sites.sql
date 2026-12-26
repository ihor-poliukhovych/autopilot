-- Sites (exact hosts) a person trusts for a project, and the links a person declined for one task (ADR 0275).
CREATE TABLE IF NOT EXISTS trusted_sites (
    project_key TEXT NOT NULL,
    host        TEXT NOT NULL,
    at          TEXT NOT NULL,
    PRIMARY KEY (project_key, host)
);

CREATE TABLE IF NOT EXISTS link_declines (
    project_key  TEXT NOT NULL,
    work_item_id TEXT NOT NULL,
    host         TEXT NOT NULL,
    at           TEXT NOT NULL,
    PRIMARY KEY (project_key, work_item_id, host)
);
