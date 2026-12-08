-- The command a running gate executes right now ("test", its start and its time limit), as JSON. NULL when none runs.
ALTER TABLE pool_status ADD COLUMN step TEXT NULL;
