-- The model and effort a run used and where each came from (cli, task, pool, project or default).
-- Nullable; runs recorded before this migration keep NULL.
ALTER TABLE runs ADD COLUMN model TEXT NULL;
ALTER TABLE runs ADD COLUMN model_source TEXT NULL;
ALTER TABLE runs ADD COLUMN effort TEXT NULL;
ALTER TABLE runs ADD COLUMN effort_source TEXT NULL;
