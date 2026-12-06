-- The last number handed out for each kind of record a project numbers (ADR "adr", D- "decision").
-- NumberAllocator reads and raises it in one IMMEDIATE transaction, so a number is never given twice.
CREATE TABLE IF NOT EXISTS number_counters (
    project_key TEXT NOT NULL,
    kind        TEXT NOT NULL,
    last_number INTEGER NOT NULL,
    PRIMARY KEY (project_key, kind)
);
