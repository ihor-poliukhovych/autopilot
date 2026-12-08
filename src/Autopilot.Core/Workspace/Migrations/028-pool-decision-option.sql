-- What a master decision chose, by meaning (task 844): the text of the chosen option, the whole option list as JSON, and
-- the decision it was carried over from. A re-triage that rewords or reorders the options is matched against these, so
-- the same question is not asked again. Rows made before keep NULL and are matched by their question only (as before).
ALTER TABLE pool_decisions ADD COLUMN chosen_option TEXT NULL;
ALTER TABLE pool_decisions ADD COLUMN options_json TEXT NULL;
ALTER TABLE pool_decisions ADD COLUMN carried_from INTEGER NULL;
