## D-069 Answers and parked cards always carry an ending, and an answered question is not asked again (accepted, 2026-12-01)

A person moves this entry to the end of `DECISIONS.md` with the next free number. D-069 is the number it has in the code comments and docs of task 622 (D-067 and D-068 are taken); change them together if another number is used.

Context: on 1 Dec 2026 the triage question "close 448 as implemented and let a person take the screenshots?" was
answered "close" three times. Each answer went in as a comment and triage ran again, which asked the same question
again; the task was closed by hand. The Inbox offered no button that ends an item.

Decision:
- Every answer option can carry an action (`TriageResult.OptionActions`, one entry per option): `close` (the task is
  done), `close-and-follow-up` (close it and create a task labelled `person` with the option's text), `retry` (back to
  the pool with the answer as a note) or `keep` (store the answer and triage again, as before). Triage sets the action of
  each option it offers. An option without an action is `keep`.
- The page sends the number of the option it picked with the answer (`option`, 1-based). The server reads the action from
  the stored triage, never from the request. With `close` or `close-and-follow-up` the task is closed, removed from the
  pool and the Inbox, and triage does not start.
- Parked cards always get endings, one click each and no other page: Retry with a note (the note goes in as a comment and
  the task gets fresh retries), Close as done, Close (not needed), Take it myself (the task leaves the pool and gets the
  label `person`) and Open in Pipeline. The card says what is left in one line (the reviewer's first request for a gate
  rejection, else the first line of the park reason).
- A question a person answered in the last 7 days is not asked again. Triage gets the earlier answers; a matching question
  is answered from them. If triage still asks, the card says "Asked again after your answer at <time>" with the earlier
  answer and Close task, Back to the pool with a note and Edit the task. It is not a new item.
- In Autopilot mode the pool master uses the same endings: `close` on an answer, Retry with a note and Close as done on a
  parked card, each with its reason in the decisions list. It never uses Take it myself. **This replaces the D-067 rule
  "only a person closes" for these cases.**
- Three causes of parking go away. (1) Work already on the branch counts: when the implementer makes no changes in a slice
  and the branch holds a "not finished" commit of that slice (or the run continues a kept branch), the slice is done once
  its build and tests pass; only no changes and no earlier commits is a failure. (2) Run output (`TestResults/`, `*.trx`,
  `coverage*`, `*.log`) is excluded in `info/exclude` when the worktree is made, and a commit drops such files from the
  index; the implementer prompt says to write run output to the system temp folder. (3) Protected paths are named: the
  implementer prompt lists the paths the tool policy blocks (`MergeGate.ProtectedPaths` and the context files) and says
  every other path of the task's Paths may be written; a task whose Paths include a blocked path gets "needs a person for
  <path>" from triage at once, with no agent run.

Consequences: the triage schema has a new required field `optionActions`; results stored before it have none and all
their options count as `keep`.
