-- additive
-- The iteration (sprint path) of the tracker item a task copy follows, so the pages can place a kept copy in its
-- release while the tracker cannot be read. One row per project and tracker item.
-- "additive" (first line): run on every open and not recorded in schema_version. Safe to run again.
CREATE TABLE IF NOT EXISTS tracker_iterations (
    project_key TEXT NOT NULL,
    external_id TEXT NOT NULL,
    iteration TEXT NOT NULL,
    PRIMARY KEY (project_key, external_id)
);
