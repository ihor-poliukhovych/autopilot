-- When the tasks of a tracker project were last read from the tracker (set after a successful, real sync or import).
-- Nullable; existing rows keep NULL (never synced). Local projects stay NULL.
ALTER TABLE projects ADD COLUMN last_synced_at TEXT NULL;
