# Flaky candidates of issue #799 (task 1153)

Checked on 19 Dec 2026 on Windows, current main plus this branch (no product or test code changed), with
`node tests/tools/repeat-test.js <project> <class> 20 3`: 20 runs of `dotnet test --no-build`, three at a time.
No CI log was read (no `gh`), so the Linux-only causes below are not ruled out.

| Test class (project) | Runs | Pass | Flaky now on Windows | Cause / fix |
|---|---|---|---|---|
| IntegrationRemoteSyncTests (Cli) | 20 | 20 | no | Failed 4 times on main in CI; not reproduced here. A Linux-only cause (for example ETXTBSY on the pre-receive hook written at line 131) needs the CI log; not fixed |
| RestartContinuationTests, `A_changed_task_text_starts_the_next_attempt_clean_from_the_base` (Core) | 20 | 20 | no | Only this test was repeated: the class takes 1 m 38 s alone, 20 runs of it did not fit the 10-minute shell limit. Likely a real breakage fixed later (ADR 0060) |
| PoolDatabaseBusyTests (Core) | 20 | 20 | no | none seen |
| AlreadyIntegratedTests (Core) | 20 | 20 | no | none seen |
| UpdateCommandTests (Cli) | 20 | 20 | no | none seen (fake `dotnet` report time stamp fixed earlier) |
| SignInTurnTests (ClaudeCode) | 20 | 20 | no | none seen |
| ScrollKeepTests (Web) | 20 | 20 | no | none seen |
| PerformanceTests (Web) | 20 | 20 | no | none seen |
| PoolOverlapModeTests (Core) | 20 | 20 | no | none seen |
| PoolUnattendedTests (Core) | 20 | 20 | no | none seen |
| PoolTriageAheadTests (Core) | 20 | 20 | no | none seen |
| KbProposalTests (Core) | 20 | 20 | no | none seen (a hard-coded migration number was fixed earlier, task 1145) |
| DependencyCascadeTests (Core) | 20 | 20 | no | none seen (unpark race fixed in #798) |

Nothing failed, so no test or product code was changed. A failure that appears only in CI on Ubuntu or macOS still
needs its log.
