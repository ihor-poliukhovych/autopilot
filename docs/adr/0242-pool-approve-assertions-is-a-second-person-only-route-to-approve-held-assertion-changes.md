# 0242. `pool approve-assertions` is a second, person-only route to approve held assertion changes

## Status

accepted

## Date

2026-12-20

## Context

ADR 0203 holds a changed assertion of an existing test for a person. The only route to approve it was the Inbox button
"Approve these assertion changes" (`POST .../pool/parked/{id}/approve-assertions`). A person working in a terminal, or
without the UI running, had no way to do it.

## Decision

- `autopilot pool approve-assertions <id>` approves the held changes of a parked task. It calls the same
  `ParkedEndings.ApproveAssertionChanges` as the Inbox route, with the same author (`LocalTaskService.DefaultAuthor()`) and the
  same `AssertionApprovalStore`: the approval is recorded for the task and the gated head, a comment lists each change, the
  task leaves the parked list and is back in the pool for the gate. The command prints each change as `file: old -> new`.
- A task that is not parked, or has no held changes, is refused: non-zero exit, the reason on stderr, nothing changed.
- The command is a direct child of `pool`, not under `pool parked` or `pool decisions`. It is on no agent list:
  not `ScheduledPromptRunner.CliCommands`, `LabelledCliCommands` or `CliCommandsFor`, not a default `allowedCommands` of any
  role, and no MCP tool (knowledge base, diagnostics) exposes it. Tests check each list.

## Consequences

- Approval stays a person's decision: an agent cannot run the command, so it cannot approve its own weakened test.
- A project whose own config adds the command to a role's `allowedCommands` would open the route; the defaults and the
  scheduled-run lists do not.
- ADR 0203 is unchanged; this record adds the second route.

## Alternatives considered

- Put it under `pool parked`: that command is on the scheduled-run list (ADR 0057), so a prefix match would let agents run it.
- Only the Inbox button: leaves terminal users without a route.
