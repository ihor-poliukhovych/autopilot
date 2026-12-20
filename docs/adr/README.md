# Architecture decision records

This folder holds the architecture decision records (ADRs) of Autopilot. An ADR records one
decision: why we made it, what we chose, and what it costs.

## Format

- Each ADR is one file named `NNNN-short-title.md`, where `NNNN` is a four-digit number
  (for example `0001-local-task-store.md`).
- Numbers are unique and never reused. A new ADR takes the next free number. When a pool task's record meets
  another record with the same number in a merge, the pool gives the task's record the next free number itself
  (ADR 0053); nobody renumbers it by hand.
- The first line is `# NNNN. Title`, and its number must equal the file name prefix.
- Copy [template.md](template.md) to start a new ADR. Every ADR has these sections:
  Status, Date, Context, Decision, Consequences, Alternatives considered.
- Status is one of `proposed`, `accepted` or `superseded by NNNN`.

## Rules

- An ADR is never edited after it is accepted, except for its status.
- To change a decision, write a new ADR that supersedes the old one. Then set the
  old ADR's status to `superseded by NNNN`, where NNNN is the new ADR's number.
- The list of records is not kept by hand. It comes from the files in this folder: list the folder, or open the
  Decisions page of the UI, which reads the title, status and date of each file. Do not add a row for a new ADR
  anywhere in this file (ADR 0234).

The test `AdrStructureTests` in `tests/Autopilot.Core.Tests/Docs` checks these rules.

Numbers of records converted from `DECISIONS.md`: D-001 to D-011 are 0001 to 0011, and D-012 to D-025
are 0015 to 0028, because 0012 to 0014 were taken by new records. Each converted record names its D number
in its Context.
| [0213](0213-closeonmerge-also-comments-the-pull-request-on-the-issue-when-it-opens.md) | closeOnMerge also comments the pull request on the issue when it opens | accepted | 2026-12-17 |
| [0214](0214-the-stayhuman-default-depends-on-autopilot-mode-and-a-not-run-review-is-retried.md) | The stayHuman default depends on Autopilot mode, and a not-run review is retried | accepted | 2026-12-17 |
| [0209](0209-the-same-unrecognised-runner-error-in-two-tasks-within-an-hour-pauses-the-pool.md) | The same unrecognised runner error in two tasks within an hour pauses the pool | accepted | 2026-12-17 |
| [0215](0215-the-comments-of-a-tracker-item-are-capped-as-a-whole-newest-first.md) | The comments of a tracker item are capped as a whole, newest first | accepted | 2026-12-18 |
| [0216](0216-a-new-worktree-is-built-once-before-the-agent-and-a-stall-never-blocks-a-file-write.md) | A new worktree is built once before the agent, and a stall never blocks a file write | accepted | 2026-12-18 |
| [0219](0219-windows-jobs-are-installed-from-an-xml-definition-with-a-working-directory.md) | Windows jobs are installed from an XML definition with a working directory | accepted | 2026-12-18 |
| [0220](0220-url-arguments-are-allowed-by-host-and-task-add-titles-may-contain-colons.md) | URL arguments are allowed by host, and task add titles may contain colons | accepted | 2026-12-18 |
| [0221](0221-an-agent-may-read-its-own-sessions-tool-results-folder.md) | An agent may read its own session's tool-results folder | accepted | 2026-12-18 |
| [0224](0224-a-schedule-may-get-web-tools-with-a-required-webfetch-host-list.md) | A schedule may get web tools, with a required WebFetch host list | accepted | 2026-12-18 |
| [0226](0226-a-persons-answer-lifts-the-masters-security-deferral.md) | A person's answer lifts the master's security deferral | accepted | 2026-12-18 |
| [0230](0230-a-task-has-at-most-one-open-pull-request-on-github.md) | A task has at most one open pull request on GitHub | accepted | 2026-12-19 |
| [0232](0232-a-workspace-migration-is-preceded-by-a-database-backup.md) | A workspace migration is preceded by a database backup | accepted | 2026-12-19 |
| [0236](0236-the-gate-can-run-a-narrow-test-set-and-leave-the-full-suite-to-ci.md) | The gate can run a narrow test set and leave the full suite to CI | accepted | 2026-12-20 |
| [0228](0228-generated-files-do-not-count-toward-the-size-limits-but-still-count-for-risk-paths.md) | Generated files do not count toward the size limits but still count for riskPaths | accepted | 2026-12-19 |
| [0229](0229-drafts-made-by-the-local-publisher-are-published-later-on-request-and-a-silent-local-publisher-is-warned-about.md) | Drafts made by the local publisher are published later on request, and a silent local publisher is warned about | accepted | 2026-12-19 |
| [0212](0212-a-needs-human-triage-waits-for-a-person-and-a-moved-branch-does-not-repeat-it.md) | A needs-human triage waits for a person, and a moved branch does not repeat it | accepted | 2026-12-17 |
| [0208](0208-an-answer-cannot-allow-a-change-on-a-blocked-path-and-a-finding-there-goes-to-a-person.md) | An answer cannot allow a change on a blocked path, and a finding there goes to a person | accepted | 2026-12-18 |
| [0227](0227-a-published-task-whose-pull-request-conflicts-with-main-is-put-back-in-the-pool.md) | A published task whose pull request conflicts with main is put back in the pool | accepted | 2026-12-18 |
