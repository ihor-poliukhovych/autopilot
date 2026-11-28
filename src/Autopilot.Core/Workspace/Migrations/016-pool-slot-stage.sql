-- What a running pool task does right now: stage, attempt number and when the stage began.
-- Only nullable columns are added; existing rows keep NULL.
ALTER TABLE pool_status ADD COLUMN stage TEXT NULL;
ALTER TABLE pool_status ADD COLUMN attempt INTEGER NULL;
ALTER TABLE pool_status ADD COLUMN stage_since TEXT NULL;
