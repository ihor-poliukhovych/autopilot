-- The head commit of the integration branch that was shown to the person at review time. The final merge is bound
-- to it: when the branch has moved since, the merge is refused. Nullable; existing rows keep NULL (not reviewed yet).
ALTER TABLE pool_integration ADD COLUMN reviewed_head_sha TEXT NULL;
