# 0243. `pool approve-assertions` is a second, person-only route to approve held assertion changes

## Status

accepted

## Date

2026-12-20

## Context

ADR 0203 holds a changed assertion of an existing test for a person. The only way to approve it was the Inbox button
"Approve these assertion changes" (`POST pool/parked/{id}/approve-assertions`). A person working in a terminal, or a
script of a person, had no command for it (issue 808, task 1158).

## Decision

- `autopilot pool approve-assertions <id> --project <key>` approves the held changes of a parked task. It calls the same
  `ParkedEndings.ApproveAssertionChanges` as the Inbox button, with the same author (`LocalTaskService.DefaultAuthor()`),
  so the approval record, the task comment and the return of the task to the pool (and so to the gate) are identical.
- It prints each approved change as `<file>: <old> -> <new>`.
- It refuses, with a reason, a non-zero exit code and no change (no approval, no comment, the task stays parked), a task that
  does not exist, is not parked, or has no held assertion changes.
- It is a direct child of `pool`, not of `pool parked` or `pool decisions`, because those two are read commands that
  agents may be given.
- It is person-only. It is on no allow-list an agent uses: not `ScheduledPromptRunner.CliCommands`, not the default
  `allowedCommands` of any role in `RolesConfig`, and no built-in MCP server (kb, diagnostics, Azure DevOps) offers an
  approval tool. Tests check each list. A project that adds the line to a schedule or role by hand widens its own
  policy; the defaults never do.

## Consequences

Good: a person can approve in a terminal. The approval cannot be given by an agent, so the review ADR 0203 asks for stays
a person's step.

Bad: there are now two routes that must keep the same behaviour; they share one function, so only the entry differs.
The scheduled-prompt allow-list matches by prefix, so a future entry such as `autopilot pool` would let agents reach it;
the test fails then.

## Alternatives considered

- Put it under `pool parked` (for example `pool parked approve`): rejected, `pool parked` is on the scheduled-prompt
  allow-list by prefix, so agents would reach it.
- A flag of `pool unpark`: rejected, `unpark` is a different decision and would hide an approval behind it.
