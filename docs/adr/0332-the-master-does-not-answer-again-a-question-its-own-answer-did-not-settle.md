# 0332. The master does not answer again a question its own answer did not settle

## Status

accepted

## Date

2026-12-30

## Context

ADR 0207 has the master review a question on arrival, once per triage. The master's own answer is written into the
task and starts a new triage, so the question counted as new after every answer. On 2026-12-30 task 1216 was answered
four times in five minutes with the same text, each time with a master run and a triage run, and one task in another
project had 178 answers.

## Decision

Refines ADR 0207 (point 1, "once per triage"):

1. When the master answered a question outside the pool and triage, run after the answer, still says needs-human, the
   question is left to the person. It is new for the master again only when something other than the master changed after
   its last answer: the task text (not the master's own answer lines), a comment by a person, or a label.
2. The master gives at most three answers per question (`MasterArrival.MaxAnswersPerQuestion`), even when the task
   changes after each one.
3. When the master stops, it stores a `left-to-you` note that says it stopped and what the person must do (answer in a
   comment, change the task, or take it). `GET /inbox` returns it as `masterReview`.
4. A question the master never answered is reviewed as before.

## Alternatives considered

- Remember only "answered once" and never look again: a person's comment or edit would not reach the master.
- Count answers only (no change check): the master would still repeat the same answer until the limit.

## Consequences

- The cost of a question the master cannot settle is one answer, not one per minute.
- A task the answer waits for is not watched on its own; its `depends-on` label and the open-task rule cover it.
- Undone answers count toward the limit.
