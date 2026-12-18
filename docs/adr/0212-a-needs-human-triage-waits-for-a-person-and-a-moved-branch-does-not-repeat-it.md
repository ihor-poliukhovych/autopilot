# 0212. A needs-human triage waits for a person, and a moved branch does not repeat it

## Status

accepted

## Date

2026-12-17

## Context

ADR 0131 kept an answered needs-human triage current when the branch moved, but an unanswered one was out of date
once the base branch or the integration branch moved. Other work merges all the time, so a pool task was triaged four
times in under two minutes, and another twice in six minutes, each time with the same question (issue 715). Every
triage is an agent run, so the budget paid for answers already given, and the question in the Inbox changed its wording
under the person who was reading it.

## Decision

This record supersedes the rule of ADR 0131 that an unanswered needs-human triage is out of date once the branch moved.

- A stored needs-human triage stays current when only the base branch or the integration branch moved. The question
  waits for a person.
- It is triaged again only when the task text changed, when the task's labels changed since the triage, or when a person
  asks for it (the triage command, the Re-triage button, an answer).
- The label fingerprint (`LabelHash`: the sorted labels without case, as a SHA-256) is stored in the triage record next
  to the text hash. A record written before the fingerprint existed counts as unchanged. An agent-ready triage ignores
  labels, as before.
- The pool no longer triages again in a loop for a moved branch, and the park "the branch kept moving, and the triage
  went stale N times" cannot happen.
- Each re-triage by the pool records its reason in the run events (`Retriage`: the task text changed, the task labels
  changed, or the pool master answered the question).
- The base commit file `<id>.base` is still written; nothing reads it for staleness any more.

## Consequences

- One question, one triage, until a person or the task itself changes something.
- A question that says "this code does not exist yet" may be out of date after the code was merged. The answer then
  comes from a person, who sees the current code, or the implementer and the gate decide on the next attempt.
- No check of the merge gate, the risk paths or the Inbox gets looser: the question still waits.
- The change can be undone with code and another record.

## Alternatives considered

- A minimum interval between repeats: ADR 0131 already turned down a time window, because it keeps the loop, only
  slower.
- Keep the loop and lower its cap: the same question is still asked again for no new reason.
