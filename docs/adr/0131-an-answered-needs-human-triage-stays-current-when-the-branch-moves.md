# 0131. An answered needs-human triage stays current when the branch moves

## Status

superseded by 0212

## Date

2026-12-09

## Context

A stored needs-human triage is not used again once the branch the code was read from has moved since the triage,
because the question often says "this code does not exist yet". Without an integration branch this is the base
branch, which moves with every merged pull request. A task whose question a person or the pool master had already
answered was triaged again and again, and was parked when such a triage failed; dependent tasks were parked behind
it. The message also named an integration branch that the project did not have (issue 375).

## Decision

- A needs-human triage is not treated as out of date when its question was answered after the triage. The pool keeps
  the answer to a tracker task as a note with its time; an answer note (one that starts with "Answer:", as the pool
  master's answer line does, also in notes written earlier) newer than the triage counts. Other notes, such as a failed
  carry into a new integration branch or a self-check note, are not answers and do not count. An answer
  written into a workspace task changes the task text, which already makes the triage out of date.
- A needs-human triage that is not answered keeps the rule: it is out of date once the branch moved.
- The message names the branch that was compared: "The base branch moved since the task was triaged." when no
  integration branch is in use, "The integration branch moved ..." when one is.

## Consequences

- An answered task is not triaged again just because other work was merged.
- If the answer makes the stored result wrong (the code it names appeared), the next attempt sees the answer and the
  new code in the task text and the gate decides.
- The not yet decided idea of staleness only for the files a question names is left out.

## Alternatives considered

- Treat a triage as out of date only after N commits or a time window: it keeps the loop, only slower.
- Compare only the files the question names: the question is free text, so the files cannot be read reliably.
