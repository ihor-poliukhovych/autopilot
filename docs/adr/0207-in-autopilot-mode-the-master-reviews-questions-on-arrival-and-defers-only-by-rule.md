# 0207. In Autopilot mode the master reviews questions on arrival and defers only by rule

## Status

accepted

## Date

2026-12-17

## Context

With Autopilot mode on, a person still decided too much by hand. A question outside the pool waited for a click
(#843). The master often left a question only because triage had written "a person must decide" into it. Tasks
labelled `person` were never shown to it, and "already done" questions waited although the evidence was in the text.

## Decision

All of this applies only with Autopilot mode on. With it off, nothing changes.

1. **On arrival.** The web page looks once a minute for Inbox questions the master has not seen in their current
   version and starts `pool master-review --arrivals`. Questions of queued pool tasks are included while no pool run
   is alive. The decision limit and the agent-run budget apply; a question they held is tried again after 30 minutes.
2. **By rule.** The master defers only on: an always-ask category in `stayHuman`; security, secrets and the gate;
   money, accounts and access; an outside write the project does not allow; a proposed ADR that asks for a person;
   real ambiguity about what the owner wants; or an answer that cannot be undone and records no ADR. The wording
   "a person must decide" is no reason. A refusal that names no rule but picks a listed option counts as that option.
3. **Security also by code.** A task labelled `security`, and a question that speaks of loosening a check (the secret
   detector, the gate, risk or protected paths), stay with a person before any model is asked.
4. **Internal contracts.** A command line option, a file format or a config key is decided, and the answer asks the
   builder for an ADR.
5. **Already done.** Outside the pool, the task is closed (with Undo) when the commit triage cites is on the base
   branch and the cited tests exist. Else it is triaged again, once. Parked tasks keep the stronger proof of ADR 0113.
6. **`person` tasks** are reviewed too. Deciding one takes the label off; Undo puts it back.
7. **Measured.** The Inbox shows per week how many questions the master answered and how many it left, by reason.
   Table `pool_master_deferrals` (migration 044) keeps the second number.

Triage is told of the mode in its prompt: not to ask for a person outside these reasons, and to cite commits and
tests when it says "already done". A schedule notice already leaves the Inbox on the schedule's next good run
(ADR 0112), so nothing changed there.

## Consequences

Good: fewer questions reach the person, and the counts show whether that holds.

Bad: more master runs. The check of cited work proves that the commit and tests exist, not that they meet the request;
Undo is the remedy. Arrivals are noticed only while the web page's server runs. The loosening check is a word match and
can leave a harmless question to a person.

## Alternatives considered

- Keep the button: the questions waited for days.
- Trust the master alone with security: a single wrong classification would loosen a check unattended.
- Run the full proof of ADR 0113 outside the pool: a master run and a test run for each claim; kept for parked tasks.
