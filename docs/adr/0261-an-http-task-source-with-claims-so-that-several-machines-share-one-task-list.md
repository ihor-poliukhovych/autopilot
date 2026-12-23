# 0261. An HTTP task source with claims, so that several machines share one task list

## Status

accepted

## Date

2026-12-23

## Context

A team keeps its tasks in a system of its own and runs Autopilot on more than one machine against the same repository.
Autopilot can import GitHub issues and Azure DevOps items, accept a task pushed with `task upsert --external`, and
report events to a command or a webhook (ADR 0033, ADR 0101, ADR 0175). None of these makes sure that two machines
never work on the same task, and none writes results back to a system that must stay the only place where a task is
written. The HTTP contract below is fixed by the owner (issue #871); a server is built against it, so a change to it
needs the owner's yes.

## Decision

Autopilot gets one generic adapter, configured per project in `intake.http`, that takes ready tasks from any system over
HTTP. It is built in slices; this record covers all of them.

1. **Settings.** `intake.http` has `enabled` (default false), `url`, `project`, `tokenEnvVar`, `runner`,
   `intervalSeconds` (default 60), `leaseSeconds` (default 900) and `autoQueue` (as `intake.github.autoQueue`, ADR 0116).
   With `enabled` false no HTTP call is made.
2. **The token** is read from the environment variable named in `tokenEnvVar`, for each call. It is never stored in a
   settings file, shown in the UI or `task show`, or written to a log or an error text (as the webhook secret, ADR 0006
   and ADR 0032). A missing variable stops the check with a message that names the variable, not its value.
3. **Calls.** Every call sends `Authorization: Bearer <token>` and JSON. The calls are those of the issue's table:
   `GET {url}/projects/{project}/tasks?state=ready&runner={runner}`, `POST {url}/tasks/{id}/claim`, the claimed list,
   `POST {url}/tasks/{id}/events`, `.../comments`, `.../release` and the optional `POST {url}/projects/{project}/tasks`.
4. **Claim before import.** A ready task is imported only after `POST /tasks/{id}/claim` (body `runner`,
   `leaseSeconds`) returned 200. A 409 means another runner holds it: nothing is imported and no error is recorded. So
   with two machines on one source and one ready task, exactly one imports it. A task already imported is not claimed
   again by the import; its lease is renewed by the pool's renewal (a later slice).
5. **Leases.** A claim is a lease of `leaseSeconds`. While the pool runs it repeats the claim for every task it holds,
   which renews the lease; a stopped pool does not, so the lease ends and the source may offer the task to another
   runner. Before each step Autopilot checks that it still holds the claim and stops work on a task it lost or that the
   source reports `withdrawn`, leaving its branch in place.
6. **External id, number and branch.** The task's external id is `<system>:<id>` with the source's stable `id`. Its public
   number, and so its branch name, is the source's `number` (a positive integer, unique in the source), so two machines
   never create the same branch for different tasks. A task whose `number` is already used by another task of the
   project is not claimed and is reported as a problem.
7. **Dependencies.** A task whose `dependsOn` are not done is not imported and not queued. A dependency counts as not
   done when it is in the same ready list or when its local copy is still open. The source decides what it offers; this
   check is a second guard.
8. **Text.** Title, body, acceptance tests (an "Acceptance tests" section built from `acceptance[]` in the order of their
   `number`) and the link `url` come from the source. The source is the only place where a task is written; an edit
   there reaches a waiting or parked task before its next step, and a running step keeps the text it started with.
9. **Events and comments** go to the source through the existing outbox, once, with an `idempotencyKey`, and are
   retried while the source cannot be reached; the pool goes on with what it holds.
10. **Answers.** A `needs-human` event carries the question. A comment a person writes in the source afterwards, read
    from the claimed list with `?after=<cursor>`, is recorded as the answer, as `task answer` does.
11. **Local task add.** In a project with this source, `task add`, the UI and follow-ups create the task through
    `POST /projects/{project}/tasks`, or are refused with a message that names the source's address when the source does
    not offer that call. No task exists only in Autopilot.
12. **Smaller additions.** The `sync.onChange` and webhook payloads gain the attempt, the gate verdict and the cost so
    far; `task show --json` gains comments and history.
13. **No names.** The code and the texts name no product or client.

## Consequences

Good: several machines share one list and never take the same task; results go back to one place; a person can answer
in the system they already use; the token has one place to live.

Bad: the source must implement the contract; a task number clash between the source and tasks already in the project
has to be solved by a person; the import trusts the source's text (it is the team's own system, behind a token).

## Alternatives considered

- **Push with `task upsert --external` and a command hook.** Works for one machine only; no claims, no answers from
  outside, no attempts, gate summary or cost.
- **One adapter per tracker.** Each new system would need new code; one small contract needs none.
- **A shared database between machines.** Couples the machines and the source's storage; HTTP keeps the source the only
  writer.
