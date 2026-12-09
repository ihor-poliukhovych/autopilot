-- The internal step ids use the display vocabulary (issue 429): the stage words of a running pool task and of a
-- background job. Safe to run again: each statement matches only an old word. The tables the stores create themselves
-- (agent_runs, pipeline_runs, pipeline_run_events) are renamed by StepIdRename when a store opens them.
UPDATE pool_status SET stage = 'build' WHERE stage = 'implementer';
UPDATE pool_status SET stage = 'build,' || substr(stage, length('implementer,') + 1) WHERE stage LIKE 'implementer,%';
UPDATE pool_status SET stage = 'approve' WHERE stage = 'gate';
UPDATE pool_status SET stage = 'review round' || substr(stage, length('reviewer round') + 1) WHERE stage LIKE 'reviewer round%';
UPDATE jobs SET step = 'build' WHERE step = 'implementer';
UPDATE jobs SET step = 'build,' || substr(step, length('implementer,') + 1) WHERE step LIKE 'implementer,%';
UPDATE jobs SET step = 'approve' WHERE step = 'gate';
UPDATE jobs SET step = 'review round' || substr(step, length('reviewer round') + 1) WHERE step LIKE 'reviewer round%';
