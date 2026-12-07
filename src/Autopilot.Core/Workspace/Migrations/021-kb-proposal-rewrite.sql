-- Why a knowledge base proposal cannot be applied to the files as they were when it was stored ("needs a rewrite"). Empty when it can.
ALTER TABLE kb_proposals ADD COLUMN rewrite_reason TEXT NOT NULL DEFAULT '';
