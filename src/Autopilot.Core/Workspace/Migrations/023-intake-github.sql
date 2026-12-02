-- GitHub issue intake: when the project's issues were last read and what that did (a short sentence for the Settings page).
-- Additive and nullable; existing rows keep NULL (never checked).
ALTER TABLE projects ADD COLUMN last_intake_at TEXT NULL;
ALTER TABLE projects ADD COLUMN last_intake_note TEXT NULL;
