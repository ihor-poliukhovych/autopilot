-- The second lease model is gone (ADR 0202): a task is locked only by the lease of ADR 0193 (task_locks), so the table
-- of per-run leases that nothing in the pool used is dropped.
DROP TABLE IF EXISTS pipeline_run_leases;
