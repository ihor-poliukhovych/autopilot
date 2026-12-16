-- A task lock and a project lock are leases (ADR 0193): a random token plus an expiry that the holder renews.
-- Release and takeover check the token, and a lock whose lease ran out is dead even when its process id is
-- alive again (Windows reuses process ids). A row written before this migration has neither value and keeps the
-- process-id rule until its holder releases it.
ALTER TABLE task_locks ADD COLUMN token TEXT NULL;
ALTER TABLE task_locks ADD COLUMN expires_at TEXT NULL;
ALTER TABLE project_locks ADD COLUMN token TEXT NULL;
ALTER TABLE project_locks ADD COLUMN expires_at TEXT NULL;
