-- The version of the knowledge keeper prompt that made a proposal; empty for a person's proposal or one made before this column.
ALTER TABLE kb_proposals ADD COLUMN keeper_prompt_version TEXT NOT NULL DEFAULT '';
