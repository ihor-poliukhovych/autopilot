# Regression links, an incident proxy after a merge

A regression link records that a task merged into the integration branch was followed by a sign of trouble (task 681,
decided by the pool master: record and show only). It is a proxy for incidents. **Trust levels, gate decisions, parks
and the re-check do not read it**; changing trust from it would be a new rule and needs its own ADR.

## What is stored

Table `regression_links` (workspace migration 026): project key, `work_item_id` (the merged task), `kind`, `source` and
`recorded_at`. The same task, kind and source is one link (unique key, `INSERT OR IGNORE`). Code: `RegressionStore` in
`src/Autopilot.Core/Runs`.

| Kind | When | Source |
|---|---|---|
| `merge-undone` | The merge into the integration branch was undone: park code `MergeUndone`, `MergeUndoneInfrastructure` or `MergeUndoneNotReady`, message not a failed check | empty |
| `verify-failed` | The build or tests after the merge failed (message starts `IntegrationService.VerifyFailedPrefix`), same park codes | empty |
| `reopened` | A task with a row in `pool_integration_merges` merged at most 14 days ago is reopened (`LocalTaskService.SetState`) | empty |
| `bug-task` | A task with the label `bug` is created and its title or body names `#<id>` of a task merged at most 14 days ago | the bug task's number |

- `MergeUndoneInfrastructure` (a worktree lock, a usage limit and the like) records a link too, by the same rule: the
  work item says a merge that is undone is a regression, whatever the cause.
- A reopen of a task merged more than 14 days ago, or never merged, and a `#<id>` of such a task, record nothing.
  The 14 days are `RegressionStore.WindowDays`; exactly 14 days counts.
- A label `bug` added to an existing task later records nothing; only creation does.

## Where it is shown

- `RunStats.Regressions` (all links of the project): `autopilot stats` (text line and `--json`), the Web run overview
  (`RunStatsView.Regressions`) and the Pipeline page's count bar ("Regressions").
- Per task: `autopilot runs` ("regressions N" on each line) and the Pipeline panel ("Regressions after merge: N", from
  the `regressions` field of `GET /api/projects/{key}/tasks/{id}/steps`). 0 for a task without links.
