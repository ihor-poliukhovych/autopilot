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
   and ADR 0032). A missing variable stops the check with a message that names the variable, not its value. The variable's
   name must start with `AUTOPILOT_TASKSOURCE_`, so the settings can send no other secret, and no `AUTOPILOT_` variable
   reaches an agent's process. The token goes only over https (http only for this machine itself), to the host of `url`;
   redirects are not followed. An answer larger than 5 MiB is not read, and a call may take 30 seconds.
3. **Calls.** Every call sends `Authorization: Bearer <token>` and JSON. The calls are those of the issue's table:
   `GET {url}/projects/{project}/tasks?state=ready&runner={runner}`, `POST {url}/tasks/{id}/claim`, the claimed list,
   `POST {url}/tasks/{id}/events`, `.../comments`, `.../release` and the optional `POST {url}/projects/{project}/tasks`.
4. **Claim before import.** A ready task is imported only after `POST /tasks/{id}/claim` (body `runner`,
   `leaseSeconds`) returned 200. A 409 means another runner holds it: nothing is imported and no error is recorded. So
   with two machines on one source and one ready task, exactly one imports it. A task already imported is not claimed
   again by the import; its lease is renewed by the pool's renewal. While no pool run is alive, the built-in schedule
   `task-source-intake` imports and queues (its shortest interval is the 5 minutes every schedule has) and starts a pool
   run as the other intakes do. A task imported with no pool to renew its claim says how long the claim lasts. An item
   of a list that cannot be used (not a task, no id, the id `.` or `..`, an empty entry in `acceptance` or `dependsOn`,
   a number that is not positive or above 1 000 000 000) is left out with one line; the rest of the list is used.
5. **Leases.** A claim is a lease of `leaseSeconds`. While the pool runs it repeats the claim for every task it holds,
   which renews the lease; a stopped pool does not, so the lease ends and the source may offer the task to another
   runner. The one exception is a task that waits for a person (its triage is needs-human, or it is parked): while no
   pool runs, the schedule `task-source-intake` renews its claim, reads its comments and delivers what is pending, so a
   question is not lost between two pool runs. The renewal comes first in each turn and has its own time limit; the
   task tried longest ago is renewed first; and it goes on beside the triage of an answer.
   The lease ends at the earlier of what was asked (`leaseSeconds`, counted from before the call) and the granted
   `leaseUntil`. Both are read by **this machine's clock**. A `leaseUntil` that is missing, unreadable or already past
   confirms nothing: a task is then not imported and the claim is given back, and work on a held task waits. So a machine
   whose clock is ahead of the source's by more than the lease confirms no claim, and says so.
   A lease that ran out is not a lost task: the next renewal claims again. Only a 409 or `withdrawn` is a lost claim; the
   local task is then closed and its branch stays. When this machine wins such a task again, the intake opens it again,
   takes it off the parked list and queues it when it was queued or parked.
   **A person who closes a task here** that never published anything gives its claim back (`/release`, after the events
   that were waiting, retried as they are). A close of a task with a published branch or a pull request, however it is
   closed (the UI, the Inbox, `task close`, the pool master), sends no `/release`, so finished work is not handed out
   again; a later `merged` or `released` event is still delivered, claiming again when the source answers 409, and
   `released` gives the claim back as usual. Nothing renews the lease of a closed task, so the claim holds in the source
   only until the lease runs out. The closed task is never imported on this machine again, also when the claim had been
   lost before. The contract has no call that keeps a released task from being offered, so the source can give it to
   another runner; a person who wants it gone closes or withdraws it in the source.
   Before each step, right before the pipeline publishes, before a draft is published, before a published task branch is
   pushed again, and before a task branch is merged into the integration branch and again before that branch moves and is
   pushed, Autopilot confirms the claim. The integration branch's own later pushes and its final pull request are not
   checked. When the source cannot confirm it, the work goes on while the lease of the last confirmed claim holds; after
   that it waits, and nothing leaves the machine. When the project's settings cannot be read, a task of the source is not
   worked on. The pool checks claims beside its loop, one check at a time.
   What this machine knows about its claims is in `source-claims.json` of the project's workspace folder, written under a
   lock file. A file that cannot be read stops the source with a message; it is not treated as empty.
6. **External id, number and branch.** The task's external id is `<system>:<id>` with the source's stable `id`. Its public
   number, and so its branch name, is the source's `number` (a positive integer, unique in the source), so two machines
   never create the same branch for different tasks. A task whose `number` is already used by another task of the
   project is not claimed and is reported as a problem.
7. **Dependencies.** A task whose `dependsOn` are not done is not imported and not queued. A dependency counts as not
   done when it is in the same ready list or when its local copy is still open. The source decides what it offers; this
   check is a second guard.
8. **Text.** Title, body, acceptance tests (an "Acceptance tests" section built from `acceptance[]` in the order of their
   `number`) and the link `url` come from the source. The text is treated as tracker text: hidden and invisible parts are
   dropped, the body is capped at 8000 characters and quoted, at most 50 acceptance tests of 500 characters are taken, so
   no line of it reads as a task field or an answer of a person. Of the source's labels only `bug` and `idea` are taken:
   every label that relaxes a gate or picks a model is set by a person on this machine. The source is the only place where a task is written; an edit
   there reaches a waiting or parked task before its next step, and a running step keeps the text it started with.
   The source's part of the title and body is kept apart from what was added here (answers, the spec section, a rewrite
   by a person or the pool master): an edit replaces only the source's part. When that part itself was rewritten here,
   the new text goes first and the whole earlier body stays below it.
9. **Events and comments** go to the source through the existing outbox, once, with an `idempotencyKey`, and are
   retried while the source cannot be reached; the pool goes on with what it holds. A 401 or 403 is treated the same
   way and uses up no try of an event: the delivery stops with a message that names the environment variable of the
   token, never its value. A 409 for an event makes the runner
   claim again and send once more; the event is dropped only when the claim is finally lost. A reason or gate summary
   that looks like it holds a secret is not sent. The write-back rules of this source apply to its tasks only: GitHub and
   Azure DevOps write-back is as set in the project.
10. **Answers.** A `needs-human` event carries the question. When it is delivered, the comments the source already holds
    are kept on the task as plain comments and the cursor moves past them: they are no answer. A comment read later from
    the claimed list with `?after=<cursor>` is the answer: it is recorded as `task answer` records it, a comment and a
    section "Answer from a person" of the text (quoted, so no line of it is a task field), which triage, the implementer
    and the reviewer read. The order of the calls decides, not any clock. The cursor is kept per task and moves only past
    comments that were taken or are the runner's own or empty. A source accepts comments of a runner only while it holds
    the claim, so another runner's comments are older than the question. A question raised without a `needs-human` event
    (a triage run by hand) takes no answer from the source; use `task answer`.
11. **Local task add.** In a project with this source, `task add`, the UI and follow-ups create the task through
    `POST /projects/{project}/tasks`, or are refused with a message that names the source's address when the source does
    not offer that call. No task exists only in Autopilot, labels are not sent (the contract has no field for them), and no
   fix task is filed for a flaky test (its runs are still counted).
12. **Smaller additions.** The `sync.onChange` and webhook payloads gain the attempt, the gate verdict and the cost so
    far; `task show --json` gains comments and history.
13. **No names.** The code and the texts name no product or client.

## Consequences

Good: several machines share one list and never take the same task; results go back to one place; a person can answer
in the system they already use; the token has one place to live.

Bad: the source must implement the contract; a task number clash between the source and tasks already in the project
has to be solved by a person; the text of the source still drives what an agent builds (it is the team's own system,
behind a token), as tracker text does; while no pool runs, a claim lasts only `leaseSeconds`, unless the task waits for a
person and the schedule runs.

**Known limits:** every machine needs its own `runner` name: two with the same name hold the same claims and can work
on the same task, and neither can tell. A released task can be offered again, and so can a closed task with a pull
request once its lease runs out before the source hears `released`. The final pull request of an integration branch is
not checked against the claims.

**Trusted from the source:** which tasks are ready, their ids, numbers, dependencies, title, text, acceptance tests and
link; the answers to claims, `leaseUntil` (never beyond what was asked) and `withdrawn`; comments of people, written after the
question, as answers. **Not trusted:** labels beyond `bug` and
`idea`; anything that would set a gate limit, a model, a permission or a setting; the size of an answer.

## Alternatives considered

- **Push with `task upsert --external` and a command hook.** Works for one machine only; no claims, no answers from
  outside, no attempts, gate summary or cost.
- **One adapter per tracker.** Each new system would need new code; one small contract needs none.
- **A shared database between machines.** Couples the machines and the source's storage; HTTP keeps the source the only
  writer.
