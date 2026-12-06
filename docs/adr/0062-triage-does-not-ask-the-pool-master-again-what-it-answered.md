# 0062. Triage does not ask the pool master again what it answered, and a person's step after the merge is not a blocker

## Status

accepted

## Date

2026-12-06

## Context

On 6 Dec tasks 763 ("close merged tasks every morning") and 766 ("GitHub intake on weekdays") went round a loop two or
three times in about 20 minutes (pool decisions 627 to 630): triage said needs-human, the pool master answered option 1
and rewrote the text, a put-back cleared the answer counter, and triage asked the same thing again. Each time the
question was that an acceptance test needs a person to create and switch on the automation in the workspace database
after the merge. No agent can do that, and the master's answer already said "a person does that after the merge".
Two things were wrong: the triage prompt treated a step only a person can do as a reason to ask, and the pool had no
memory of an answer that survives a put-back (the counter of ADR 0036's cap is cleared by it).

## Decision

1. The triage prompt: a step that only a person can do after the merge is not a reason for `needs-human` when the text
   names who does it. Triage answers `agent-ready` and keeps the step as an acceptance criterion worded "After the
   merge, a person ...". A question the text already answers (an "Answer:" or "Decided (pool master):" line) is not asked again.
2. The pool, before it puts a needs-human question to the master: if an earlier answer decision of the master for this
   task (not undone, not a self-answered default) was for a question that shares at least half of its longer words with
   the one triage asks now, the pool does not ask the master again. It parks the task with the code `MasterStopped` and
   the reason "The pool master answered this task N time(s) and triage asked again after the answer: ...". The
   decisions are the memory, so a put-back does not reset it. A different question is put to the master as before.

## Consequences

Good: no third round; a person sees why the task waits and which question came back. A task whose only open item is a
person's step after the merge goes on to the agent.

Bad: the match is by words, so a reworded repeat may slip through once (the old cap of two answers still ends it) and a
real new question that is close to an old one parks for a person. A person who edits the text and puts the task back
still meets the guard when triage asks a similar question; they answer it or close the task.

## Alternatives considered

- Compare the `topic` field: it is mostly `other`, so it would match unrelated questions.
- Keep the count only: a put-back clears it, which is how the loop happened.
- Add a post-merge field to the task or to `TriageResult`: a contract change for what the criteria text can say.
