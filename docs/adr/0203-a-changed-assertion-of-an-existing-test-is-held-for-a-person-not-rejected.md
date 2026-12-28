# 0203. A changed assertion of an existing test is held for a person, not rejected

## Status

accepted

ADR 0285 supersedes the part that keeps a removed assertion as a plain rejection, and records each change with its test.
The rest of this record stands.

## Date

2026-12-16

## Context

`RedTestGuard.CheckExisting` rejects a change with `existingtest.loosened` whenever an assertion line of a test file that
existed at the base is missing from the new file, whatever the new line says. Some tasks need exactly that: a task that adds
a migration has to change `HaveCount(3)` to `HaveCount(4)` in the tests that count migrations. If the implementer leaves the
assertion alone, the tests fail; if it changes it, the guard rejects. A retry gives the same result, and no setting or task
field let a person approve the change (issue 687).

## Decision

- The guard also returns each changed assertion: file, old line and new line (`RedTestCheck.Changes`).
- When the only thing that rejects the change is `existingtest.loosened` (the build, tests, scope, review and every other
  check passed), the gate does not reject it for good. It holds the task for a person: the run ends as a rejection with
  `ImplementResult.AssertionChangeReason`, and the pool parks the task with the new park code `AssertionChanges`
  (a person decides; the re-check never puts it back). The park reason lists each change as
  `<file>: `<old line>` -> `<new line>``. Any other finding, a removed assertion or a removed or skipped test included,
  is still a plain rejection.
- The Inbox shows the parked card with the list and the action "Approve these assertion changes"
  (`POST pool/parked/{id}/approve-assertions`). Approving records the held changes for the task and the head commit that was
  gated (`assertion-approvals.json` in the project folder of the workspace, like the other gate stores, so no migration),
  adds a comment to the task and puts it back in the pool. The gate then passes those changes.
- An approval covers exactly the changes the person saw. When a later head commit changes further assertions (or the same
  assertion to another line), those changes are not approved and the task is held again with the new list. A later head
  commit without further changes (for example a merge of the base) keeps the approval.
- A task text can approve up front. A line `Allowed assertion changes: <test file path>` approves assertion changes in that
  file. Paths are repository-relative, with `/` or `\`, optional backticks, several separated by commas or semicolons, or on
  several such lines; a line may start with `- `. A path is the whole path, never a pattern. A changed assertion in any other
  file is still held.
- The green-test step of a custom pipeline no longer rejects `existingtest.loosened` by itself; the gate that follows decides
  (it runs in every pipeline).

## Consequences

Good: a legitimate change of an existing assertion gets through with one click or one line in the task, and a person sees the
exact lines. The held run stays on its branch, so nothing is lost.

Bad: a custom pipeline whose gate is missing no longer stops a loosened existing assertion at the green-test step. An
approval is per change, not per head commit alone, so a person approving a change that the implementer later reverts and
repeats is not asked again.

## Alternatives considered

- Reject always, as before: the task cannot pass either way.
- A setting that turns the guard off: it removes the protection for every task.
- Approval per head commit only: a base merge would change the head and ask again for the same lines.
