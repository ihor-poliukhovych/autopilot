-- ADR 0070: Windows exit codes 0xC0000142 and 0xC000013A are a failure of the host, not of the task. Tasks parked for
-- one of them get the infrastructure code HostFailure, whatever code their words gave them, so the re-check puts them
-- back. The words are those of HostFailures.IsText.
UPDATE pool_parked SET code = 'HostFailure'
WHERE instr(lower(reason), 'exit code -1073741502') > 0
    OR instr(lower(reason), 'exit code -1073741510') > 0
    OR instr(lower(reason), 'exited with code -1073741502') > 0
    OR instr(lower(reason), 'exited with code -1073741510') > 0;
