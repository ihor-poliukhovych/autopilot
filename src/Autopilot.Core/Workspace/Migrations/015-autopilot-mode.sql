-- Autopilot mode: pool-level override of the two master settings, and the flag on master decisions.
-- Only nullable columns are added; existing rows keep NULL (override not set, decision not self-answered).
ALTER TABLE pool_overrides ADD COLUMN answer_human_questions INTEGER NULL;
ALTER TABLE pool_overrides ADD COLUMN stay_human TEXT NULL;
ALTER TABLE pool_decisions ADD COLUMN self_answered_for_human INTEGER NULL;
