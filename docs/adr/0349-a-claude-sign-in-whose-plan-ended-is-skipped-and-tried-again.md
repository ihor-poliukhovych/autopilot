# 0349. A Claude sign-in whose plan ended is skipped and tried again

## Status

accepted

## Date

2027-01-02

## Context

A plan can end, or a payment can be overdue, while the login stays. `claude auth status` then still says signed in, but every run
ends at once with an error that says Claude Code can't use the subscription. Autopilot did not know this answer. With two sign-ins, one of
them in this state, each run that landed on it counted as a failure of the task, and two such failures paused the whole pool although the
other sign-in worked. ADR 0074 already takes a sign-in out for a usage limit (until its reset) and for a lost login (until a
person signs in), but this state has no reset time and a new login does not end it.

## Decision

An ended plan is a third reason of the same mechanism of ADR 0074, with no new table and no new step.

1. **Recognised in one place.** Only the result of a Claude Code call that ended in an error (`is_error`), and whose text starts with that
   sentence, gives the failure kind `PlanEnded`. Only this kind takes a sign-in out. A good answer, a task text, a test log or an error that
   quotes the sentence further on does not. The error text Autopilot makes starts with a fixed reason; the steps that
   get only text (triage, the master) accept it at the start of the text or behind Autopilot's own "… failed: ".
2. **Skipped like a limit.** The run starts again at once on another sign-in, a resumed one with a new session there. No retry, no failure
   and no agent run of the budget is counted.
3. **Tried again after 30 minutes.** Claude Code names no time, and only a payment changes the answer. A try costs one call that
   fails before its first turn and then moves on, so it can be frequent; half an hour brings a paid plan back soon. Resuming the pool and
   **Check** in Settings try it sooner. A run or a check that works puts it back.
4. **The pool pauses only when no sign-in can be used.** The pause gives the reason of the sign-in that comes back first, a limit
   or an ended plan, and lasts until then. An unattended pool starts again by itself, as after a limit. With the one default sign-in the same
   pause holds.
5. **A person sees it.** The Inbox, the sign-in line of the Pool page, Settings, `autopilot pool status` and `autopilot doctor` name the
   sign-in and say that its plan ended or a payment is due, until it works again, also between two tries.

## Consequences

- One unpaid plan no longer stops the work of the others.
- While no plan is paid, an unattended pool starts every 30 minutes, fails its first call and pauses again.
- When Claude Code changes the sentence, the answer is an unknown error again, and ADR 0209 pauses the pool after two tasks.

## Alternatives considered

- Treat it as a lost login: it would stay out until a person acts in Autopilot, also after the payment, and the advice to sign in again is wrong.
- Treat it as a usage limit: the pages would promise a reset that never comes.
- Search the sentence in any text, as for a limit: a task about this very message would then pause the pool.
- Leave a sign-in out for one project or for a time: useful, but another change.
