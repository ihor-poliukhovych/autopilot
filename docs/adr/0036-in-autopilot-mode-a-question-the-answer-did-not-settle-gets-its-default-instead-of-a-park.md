# 0036. In Autopilot mode a question the answer did not settle gets its default instead of a park

## Status

accepted

## Date

2026-12-05

## Context

Task 749. In one week 17 tasks were parked with "The task is still not ready after the master's answer". Triage asked a
free-text question, the master answered in free text, and the second triage said needs-human again. ADR 0024 lets the
pool master answer questions and park what it must not decide; it has no step for a question the answer did not settle.

## Decision

Triage writes a question as a record: numbered options and a recommended option, which is the safe default. The master
answers by option number; a number outside the list is no answer. The chosen option goes into the task as a fact
(`Decided (pool master): option N — <text>`) before the second triage runs.

When the second triage still says needs-human, the pool applies the question's default option instead of parking, but
**only in Autopilot mode**. It writes `Assumed (pool master): option N — <text>` into the task, stores a decision with
`selfAnsweredForHuman` (it is listed under "Answered in Autopilot mode" and has Undo), stores the triage of the new text
as agent-ready, and the task goes on to the implementer.

The default is never applied, and the task is parked as before, when:

- Autopilot mode is off;
- the question has no recommended option;
- its category is one a person always keeps: contracts, stored-data, rules, settings, secrets, paid, or a category in
  `pool.master.stayHuman`, whether it comes from triage or from the master;
- the question or the task is about security or authentication (a word check in code, so it also holds when triage
  filed the question as `other`);
- the task's expected write paths match a risk path of the project.

Undo of such a decision removes the assumption from the task, reopens the question and parks the task again.

## Consequences

Good: fewer tasks wait for a person on a question whose safe answer is already known; every default is written in the
task and can be undone in one click.

Bad: a task can be implemented on an assumption a person would not have made; the security word check is deliberately
broad and parks some harmless questions. Both can be widened or narrowed later in code.

## Alternatives considered

- Apply the default whether or not Autopilot mode is on: a person who did not agree to self-answered decisions would find
  tasks done on assumptions.
- Ask the master again after a failed second triage: ADR 0024's cap of answers per task exists because a third answer does
  not unblock it either.
- Keep parking: the 17 parked tasks show the cost.
