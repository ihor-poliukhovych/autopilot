# 0170. Autopilot runs the project's check after a deploy and never deploys

## Status

accepted

## Date

2026-12-13

## Context

Task 1052 (GitHub issue 563). The Verify step had two chips, dev and prod, that a person turned green with the labels
`verified:dev` and `verified:prod`. After a merge the loop therefore waited for someone to remember to check. A project
usually has a command that tells whether a deployed change works (a smoke test, a health probe). Autopilot must be able to run
it, but deploying is the project's own pipeline and carries credentials and risk that Autopilot does not hold.

## Decision

- Autopilot runs the project's own check after a deploy. It never deploys, never starts a deploy and never changes an
  environment. The deploy is detected from the label `deployed:<env>` on the task; the check only reads what the deploy made.
- Setting `verify.checkCommand`, an optional map keyed by environment (`"dev"`, `"prod"`). Each value is an object
  `{ "args": ["<executable>", "<argument>", ...], "timeoutSeconds": 300 }`: the arguments as a list (no shell) and a time limit
  in seconds (default 300, at most 86400). `verify.environments` stays a list of strings. A file without the map loads and
  behaves as before: no command runs and the verification stays manual.
- `schedule tick` runs the check once for a task that has `deployed:<env>` and has neither `verified:<env>` nor
  `verify-failed:<env>`. There is no agent run. The command starts in the project folder with `AUTOPILOT_TASK_ID`,
  `AUTOPILOT_MERGE_COMMIT` (the merge commit stored for the task, empty when none) and `AUTOPILOT_ENVIRONMENT`.
- Exit code 0: the task gets `verified:<env>` (with prod also `verified:dev`) and a history line that names the check. Any
  other exit code, a start failure or the time limit: the task gets `verify-failed:<env>`, no `verified:<env>`, and a history
  line with the end of the output (1500 characters, redacted with `SecretRedactor`). The Verify chip of that environment is
  red with that text. The task does not move to Done. A failed check files no task.
- "Check again" (`POST /api/projects/{key}/tasks/{id}/check-again` with the stage, and a button on the task) runs the check
  again. A pass removes `verify-failed:<env>` and sets `verified:<env>`. A person can still set `verified:*` by hand.

## Consequences

Good: with a check wired in, a deployed task reaches Done without a person, and a failure is visible on the chip with its
reason. The check command is the project's code, run with the project's own rights, like the gate commands.

Bad: the check runs on the computer that runs the tick, so it needs the project's network access and tools there. The
failed state needs a person (or the next issue, which files a task from it) to act.

## Alternatives considered

- A shell string as the command: rejected for the same reason as the other command settings that take lists: quoting differs
  per platform and a string invites injection from a task id.
- Letting Autopilot start the deploy: rejected; it is outside the tool's trust boundary (ADR 0010, ADR 0109).
- Storing the run state in a new table: not needed; the labels `verified:<env>` and `verify-failed:<env>` already say whether
  the check ran, so "once" needs no extra record.
