## D-067 Answers and parked cards always carry an ending, and an answered question is not asked again (accepted, 2026-12-01)

Move this entry to the end of `DECISIONS.md` (the implementer run could not write that file).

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
- Parked cards always get a button that ends them, and a question that was answered is not asked again; these come in the
  later slices of task 622 and are recorded here so the rule is one decision.

Consequences: the triage schema has a new required field `optionActions`; results stored before it have none and all
their options count as `keep`.
