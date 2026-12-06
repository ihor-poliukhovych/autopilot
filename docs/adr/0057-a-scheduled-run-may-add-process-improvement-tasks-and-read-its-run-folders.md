# 0057. A scheduled run may add process-improvement tasks, move them in the pool and read its run folders

## Status

accepted

## Date

2026-12-06

## Context

Task 788. It extends ADR 0055 (D-109). The automation "Daily process review" reads how the pool and its tasks went and
turns problems of Autopilot into tasks. For that a scheduled run must read the project's run folders (`out/runs/<task>`,
the pool run log), which can lie in the workspace, outside the repository the path guard allows; it must add tasks; and it
must put a critical one at the front of the pool. The owner chose (6 Dec) to allow `pool add` and `pool move` for tasks
with the label `process-improvement`.

## Decision

- The allowed lines of a scheduled run (`ScheduledPromptRunner.CliCommandsFor`) gain `pool decisions` and `pool parked`
  (reads), and three lines with a fixed option, each after `--project <own key>`:
  `task add --label process-improvement`, `pool add --require-label process-improvement`,
  `pool move --require-label process-improvement`. The fixed option is part of the allowed prefix, so it cannot be left
  out, and the tool policy refuses a second `--label` or `--require-label` (also `--label=x`), on top of the rules of
  ADR 0055 against another `--project` or any `--workspace`.
- At most 3 `task add` calls per run (`ScheduledPromptRunner.MaxTaskAdds`). The policy file carries `CommandLimits` (an
  allowed line mapped to its cap); the PreToolUse hook counts each allowed call of a capped line in a file next to the
  tool-call counter (`CommandLimits.Check`) and denies the fourth with exit code 2.
- `pool add` and `pool move` have a new option `--require-label <label>`: when it is given, the command checks every task
  first and, if one does not exist or lacks the label, prints a message and exits 1 with the pool unchanged.
- `pool remove`, `pool pause`, `pool resume`, `pool unpark`, `pool clear` and `pool run` stay off the list, so the policy
  denies them.
- `task add` takes a title of several words and `task comment` a text of several words (joined with a space), and
  `task add --label` takes one value per option, because a scheduled run has no quotes in its shell commands and a label
  that swallowed the title words would make the fixed label useless.
- The policy and the run request get `ReadOnlyFolders`: a full path inside one of them is read with Read, Grep and Glob,
  and Write, Edit and the other writers are denied there. A scheduled run gets the project's own `out` folder. Another
  project's folder is outside every allowed folder and is denied. `.autopilot/**` in the repository stays protected for
  writing.
- The prompt of the automation is `docs/schedules/process-review.md`; a person loads it and turns the schedule on
  (`docs/knowledge/schedules/how-schedules-run.md`).
- The implementer role is unchanged: no autopilot command in its list or policy.

## Consequences

Good: the review works from facts in the run folders, and its reach is a short list checked in code.

Bad: a schedule's prompt can now create tasks with one label and put such a task in the pool, where the pool runs it.
The label is the only guard, and a person can add the label to any task, so a person's trust in the label matters. The
whole `out` folder of the project (cache, triage, jobs too) is readable, not only the runs. The task body is passed
through `--body-file` with a scratch file in the repository folder, because `--body` needs quotes.

## Alternatives considered

- Only `task add` with no pool commands: a critical failure would wait in the Inbox for a person.
- Allow every `pool` command: `pool clear` and `pool run` lose or start work.
- Check the label in the policy instead of in the CLI: the policy sees only the command line, not the task's labels.
- Allow the workspace as a whole to be read: it would reach other projects' runs.
