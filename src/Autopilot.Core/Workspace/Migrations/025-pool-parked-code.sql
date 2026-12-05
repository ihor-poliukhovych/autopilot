-- The code of a park (task 744): what kind of park it is, so neither the re-check nor the page parse the reason text.
-- The reason text stays for display.
ALTER TABLE pool_parked ADD COLUMN code TEXT NULL;

-- Rows that exist today get the code today's words give them. The order and the words are those of
-- ParkCodes.Infer (a test runs both on the same reasons): the prefixes the re-check writes, "already done", a failed
-- dependency, the decision limit, a triage running elsewhere, a master that stopped answering, the stay-for-a-person words, used-up retries, an undone
-- merge, an infrastructure error, a dependency cycle, an undone answer, and last the not-ready words. A reason none of
-- them matches keeps a NULL code.
UPDATE pool_parked SET code = CASE
    WHEN instr(reason, 'Blocked: the agents cannot ') = 1 THEN 'BlockedFiles'
    WHEN instr(reason, 'Stays for you: ') = 1 THEN 'StaysForYou'
    WHEN instr(reason, 'Triage says the work is already done') = 1 THEN 'AlreadyDone'
    WHEN instr(lower(reason), 'triage says needs-human: already done') > 0 THEN 'AlreadyDoneLegacy'
    WHEN reason LIKE '%depends on a task that did not finish (task _% %' THEN 'DependencyParked'
    WHEN instr(reason, 'The master already made') = 1 THEN 'DecisionLimit'
    WHEN instr(reason, 'Waiting: the triage of this task is running') = 1 THEN 'TriageElsewhere'
    WHEN instr(reason, 'The pool master answered this task ') = 1
        AND instr(lower(reason), 'does not answer it again') > 0 THEN 'MasterStopped'
    WHEN instr(lower(reason), 'did not decide') > 0
        OR instr(lower(reason), 'irreversible') > 0
        OR instr(lower(reason), 'always left to a person') > 0
        OR instr(lower(reason), 'a person decides') > 0
        OR instr(lower(reason), 'gave no answer') > 0
        OR instr(lower(reason), 'defect in autopilot') > 0
        OR instr(lower(reason), 'decisions in this run') > 0
        OR instr(lower(reason), 'does not answer it again') > 0 THEN 'AlwaysHuman'
    WHEN instr(lower(reason), 'retries are used up') > 0 THEN 'RetriesUsedUp'
    WHEN instr(lower(reason), 'merge was undone') > 0
        OR instr(lower(reason), 'gate rejected') > 0 THEN 'MergeUndone'
    WHEN instr(lower(reason), 'creating worktree') > 0
        OR instr(lower(reason), 'worktree add') > 0
        OR instr(lower(reason), 'could not create the worktree') > 0
        OR instr(lower(reason), 'could not set up the worktree') > 0
        OR instr(lower(reason), 'worktree setup failed') > 0
        OR instr(lower(reason), 'could not create work tree') > 0
        OR instr(lower(reason), 'worktree is locked') > 0
        OR instr(lower(reason), 'is already checked out') > 0
        OR instr(lower(reason), 'in use by another process') > 0
        OR instr(lower(reason), 'index.lock') > 0
        OR instr(lower(reason), '.lock'': file exists') > 0
        OR instr(lower(reason), 'git lock') > 0
        OR instr(lower(reason), 'usage limit') > 0
        OR instr(lower(reason), 'limit will reset') > 0
        OR lower(reason) LIKE '%hit your%limit%'
        OR instr(lower(reason), 'not logged in') > 0
        OR instr(lower(reason), '/login') > 0
        OR instr(lower(reason), 'invalid api key') > 0
        OR instr(lower(reason), 'authentication_error') > 0
        OR instr(lower(reason), 'oauth token') > 0
        OR instr(lower(reason), 'rate limit') > 0
        OR instr(lower(reason), 'rate_limit') > 0
        OR instr(lower(reason), 'overloaded') > 0
        OR instr(lower(reason), 'could not start') > 0
        OR instr(lower(reason), 'the policy hook did not run') > 0 THEN 'TransientLock'
    WHEN instr(lower(reason), 'dependency cycle') > 0 THEN 'DependencyCycle'
    WHEN instr(lower(reason), 'answer given in autopilot mode was undone') > 0 THEN 'AnswerUndone'
    WHEN instr(lower(reason), 'not ready') > 0
        OR instr(lower(reason), 'could not be triaged') > 0
        OR instr(lower(reason), 'needs-human') > 0 THEN 'NotReady'
    WHEN instr(lower(reason), 'waiting') > 0
        OR instr(lower(reason), 'waits for') > 0
        OR instr(lower(reason), 'wait for') > 0
        OR instr(lower(reason), 'depends on') > 0
        OR instr(lower(reason), 'dependency') > 0 THEN 'Waiting'
    ELSE NULL
END
WHERE code IS NULL;

-- An undone merge keeps the re-check result its words gave it before codes (ParkCodes.Infer does the same): an
-- infrastructure word puts it back once, a not-ready word puts it back. The page shows all three the same.
UPDATE pool_parked SET code = CASE
    WHEN instr(lower(reason), 'creating worktree') > 0
        OR instr(lower(reason), 'worktree add') > 0
        OR instr(lower(reason), 'could not create the worktree') > 0
        OR instr(lower(reason), 'could not set up the worktree') > 0
        OR instr(lower(reason), 'worktree setup failed') > 0
        OR instr(lower(reason), 'could not create work tree') > 0
        OR instr(lower(reason), 'worktree is locked') > 0
        OR instr(lower(reason), 'is already checked out') > 0
        OR instr(lower(reason), 'in use by another process') > 0
        OR instr(lower(reason), 'index.lock') > 0
        OR instr(lower(reason), '.lock'': file exists') > 0
        OR instr(lower(reason), 'git lock') > 0
        OR instr(lower(reason), 'usage limit') > 0
        OR instr(lower(reason), 'limit will reset') > 0
        OR lower(reason) LIKE '%hit your%limit%'
        OR instr(lower(reason), 'not logged in') > 0
        OR instr(lower(reason), '/login') > 0
        OR instr(lower(reason), 'invalid api key') > 0
        OR instr(lower(reason), 'authentication_error') > 0
        OR instr(lower(reason), 'oauth token') > 0
        OR instr(lower(reason), 'rate limit') > 0
        OR instr(lower(reason), 'rate_limit') > 0
        OR instr(lower(reason), 'overloaded') > 0
        OR instr(lower(reason), 'could not start') > 0
        OR instr(lower(reason), 'the policy hook did not run') > 0 THEN 'MergeUndoneInfrastructure'
    WHEN instr(lower(reason), 'not ready') > 0
        OR instr(lower(reason), 'could not be triaged') > 0
        OR instr(lower(reason), 'needs-human') > 0
        OR instr(lower(reason), 'waiting') > 0
        OR instr(lower(reason), 'waits for') > 0
        OR instr(lower(reason), 'wait for') > 0
        OR instr(lower(reason), 'depends on') > 0
        OR instr(lower(reason), 'dependency') > 0 THEN 'MergeUndoneNotReady'
    ELSE 'MergeUndone'
END
WHERE code = 'MergeUndone';

-- A park that stays for a person keeps the page group its words gave it before codes (ParkCodes.Infer does the same):
-- used-up retries, an undone merge, an undone answer and a not-ready question each keep theirs; the re-check never
-- puts any of them back.
UPDATE pool_parked SET code = CASE
    WHEN instr(lower(reason), 'retries are used up') > 0 THEN 'RetriesUsedUpStays'
    WHEN instr(lower(reason), 'merge was undone') > 0
        OR instr(lower(reason), 'gate rejected') > 0 THEN 'MergeUndone'
    WHEN instr(lower(reason), 'answer given in autopilot mode was undone') > 0 THEN 'AnswerUndone'
    WHEN instr(lower(reason), 'needs-human') > 0
        OR instr(lower(reason), 'not ready') > 0
        OR instr(lower(reason), 'could not be triaged') > 0 THEN 'NotReadyStays'
    ELSE 'AlwaysHuman'
END
WHERE code = 'AlwaysHuman';

-- Files the agents cannot write, ahead of a failure whose own words (after " | Before: ", which every such reason
-- carries) keep the task for a person: never put back.
UPDATE pool_parked SET code = 'BlockedFilesStays'
WHERE code = 'BlockedFiles' AND (
        instr(lower(substr(reason, instr(reason, ' | Before: ') + 11)), 'did not decide') > 0
        OR instr(lower(substr(reason, instr(reason, ' | Before: ') + 11)), 'irreversible') > 0
        OR instr(lower(substr(reason, instr(reason, ' | Before: ') + 11)), 'always left to a person') > 0
        OR instr(lower(substr(reason, instr(reason, ' | Before: ') + 11)), 'a person decides') > 0
        OR instr(lower(substr(reason, instr(reason, ' | Before: ') + 11)), 'gave no answer') > 0
        OR instr(lower(substr(reason, instr(reason, ' | Before: ') + 11)), 'defect in autopilot') > 0
        OR instr(lower(substr(reason, instr(reason, ' | Before: ') + 11)), 'decisions in this run') > 0
        OR instr(lower(substr(reason, instr(reason, ' | Before: ') + 11)), 'does not answer it again') > 0);
