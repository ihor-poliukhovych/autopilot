-- Open GitHub issues the intake skipped for having no configured label, shown once as an Inbox card (ADR 0279).
-- state is shown (the card waits for a person), ignored (a person said no) or imported (a person's click made the task).
-- The title, text and labels are the issue's own words, kept as data; they become a task only through LocalTaskService.Import.
CREATE TABLE IF NOT EXISTS skipped_issues (
    project_key    TEXT NOT NULL,
    repository     TEXT NOT NULL,
    number         INTEGER NOT NULL,
    title          TEXT NOT NULL,
    body           TEXT NOT NULL,
    url            TEXT NOT NULL,
    labels         TEXT NOT NULL,
    author         TEXT NULL,
    author_is_bot  INTEGER NOT NULL DEFAULT 0,
    state          TEXT NOT NULL,
    shown_at       TEXT NOT NULL,
    PRIMARY KEY (project_key, repository, number)
);
