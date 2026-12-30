# 0331. The pool chooses the Claude sign-in by the usage that is left

## Status

accepted

## Date

2026-12-30

## Context

ADR 0074 gives each new agent run the next sign-in in turn and looks at no usage. With one subscription at 90 % of its week and another at 7 %, both still got half of the work: the first ran into its limit days before its reset. The owner asked on 2026-12-29 that the pool balances by itself. Claude Code 2.1.358 now prints the usage without an agent run: `claude -p "/usage"` in the config folder of a sign-in gives `Current session: 19% used ... resets Dec 30, 1:20am (Europe/Warsaw)` and `Current week (all models): 7% used ... resets Jan 4, 2027, 9pm (Europe/Warsaw)`. It has no machine-readable form of this, so the text is parsed.

The text can be a cached reading and does not say so: for one sign-in it stayed at the same percentage for 48 minutes while 75 agent runs used it. The time of the reading is `cachedUsageUtilization.fetchedAtMs` in `.claude.json` of the config folder (the home folder for the default sign-in).

## Decision

1. **One reader per workspace.** `ClaudeSignInUsageReader` runs `claude -p "/usage"` per sign-in and stores the answer in `claude_sign_in_usage` (migration 049, one row per sign-in name). It is called from the pool loop, in the background, never in a run's path and never per run. A check is claimed by writing `checked_at` under `BEGIN IMMEDIATE` (as `ClaudeSignInRotation` does for the turn), so several pools or processes read each sign-in once per interval (5 minutes). The claim does not clear `error`. Times are written with `Db.Stamp` in UTC and compared as parsed values. With fewer than two sign-ins nothing is read.
2. **An old reading is never shown or used as a current one.** The age counts from `fetchedAtMs`, not from the time Autopilot asked. A reading older than 15 minutes, or one whose time cannot be found, is not stored over the last good one: `error` says why and the row is not current. Pool page, Settings and the choice use only current readings.
3. **The choice.** `ClaudeSignInRotation.Next()` reads only stored rows. A sign-in at or above the limit in its session or its week, whose reset has not passed, gets no new run while another has room. When every sign-in with room has a current reading, they are picked at random in proportion to what is left of the week (`100 - used`, at least 1), so 90 % against 7 % gives about one run in ten to the first. A week or session whose reset time has passed counts as unused. In every other case (a missing, old or unreadable reading, or every sign-in above the limit) the sign-ins take turns as in ADR 0074, until Claude Code reports the real limit and the sign-in is put out as before (`claude_sign_in_out`). A resumed run stays on its sign-in; one sign-in changes nothing and reads nothing.
4. **Failure never stops the pool.** Unreadable text, a time-out, a start failure or an old reading is stored in `error` and told once in the pool log (not again while the error text is the same). Taking turns goes on.
5. **The limit** is the workspace setting `claude.usageLimitPercent`, default 95 (1 to 100).
6. **`week_percent` holds the limit for all models** (`Current week (all models)`), not the limit of one model.
7. **The row of a sign-in is deleted** when the sign-in is removed or added, so a reused name never shows the reading of another account.
8. **`pool.budget.stopAtUsagePercent` stays not active.** The readings only choose the sign-in; nothing stops a pool at a percentage, and no stop is switched on for an existing project. A later decision may connect the setting to the readings.

## Alternatives considered

- Keep taking turns and let a person remove and add sign-ins by hand: this is the problem the owner reported.
- Read the usage before every run: slow, in the path of a run, and it would call Claude Code once per run for every sign-in.
- Trust the text of `/usage` without the age: it can be a cache that stayed the same for 48 minutes, so a sign-in could look free when it was not.

## Consequences

- The Pool page and Settings show session and week usage with the reset times and say why a sign-in gets no new runs.
- The text format is Claude Code's and may change; then the reading is unreadable and the pool takes turns, with one warning.
- Mixed state (some sign-ins with a current reading, some without) takes turns, which is the safe old behaviour.
- ADR 0074 stays as it is, apart from its status line.
