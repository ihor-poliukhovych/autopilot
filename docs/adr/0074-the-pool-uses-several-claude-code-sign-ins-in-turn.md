# 0074. The pool uses several Claude Code sign-ins in turn

## Status

accepted (the choice of the sign-in is extended by [0331](0331-the-pool-chooses-the-claude-sign-in-by-the-usage-that-is-left.md); turns remain the fallback; an ended plan is added by [0348](0348-a-claude-sign-in-whose-plan-ended-is-skipped-and-tried-again.md))

## Date

2026-12-07

## Context

Every agent run is a `claude -p` call on a subscription (ADR 0003). Today Autopilot uses one Claude Code login per
computer: the one in the default config folder, or in the folder `CLAUDE_CONFIG_DIR` names where Autopilot runs.
`ClaudeEnvironment.AccountVariables` passes `CLAUDE_CONFIG_DIR`, `CLAUDE_SECURESTORAGE_CONFIG_DIR` and the user name
to every `claude` process, and `ClaudeAuth` checks the sign-in in that folder.

A person can have more than one subscription of their own. With one login, when that subscription hits its usage
limit the pool pauses until the reset (`UsageLimit`, `UsageLimitRestart`), while the other subscription is not used
at all. Switching means signing in again by hand ("Sign in with another account"), which replaces the login instead
of adding one, and then the first subscription idles.

Claude Code keeps everything about a login in its config folder: on Windows and Linux the login is a file in that
folder; on macOS it is a keychain entry keyed by the config folder. Stored sessions (`--session-id`, `--resume`) also
live in that folder. So a config folder is a complete, separate sign-in, and several can live side by side.

The config has `pool.budget.stopAtUsagePercent`, and `PoolRunner` stops when `PoolRunner.UsagePercent` reports a
value at or above it. Nothing sets `UsagePercent` today, so the setting has no effect.

## Decision

- **A workspace holds a list of sign-ins.** A sign-in is a name plus its own Claude Code config folder
  (`CLAUDE_CONFIG_DIR`, and on macOS the matching keychain entry). The list belongs to the workspace, not to a
  project: every project of the workspace uses the same sign-ins. One sign-in with the default folder is today's
  behaviour and stays the default; nothing changes for a person who adds no sign-in.
- **Each agent run takes the next available sign-in in turn** (round robin over the sign-ins that are not at their
  limit and are signed in). So all subscriptions are used at the same time and wear down together. Usage
  percentages and token counts are not used to choose. A run that continues an earlier Claude session (`--resume`)
  keeps the sign-in of that session, because the session is stored in that sign-in's config folder.
- **A usage limit belongs to a sign-in, not to the pool.** When Claude Code says the limit is hit (the text
  `UsageLimit.IsUsageLimit` matches, with the reset time it parses), that sign-in is skipped until its reset, and the
  interrupted agent run is started again at once on another sign-in. That restart does not count as a task failure
  and uses no retry. A run that was resuming a session on the limited sign-in starts a new session on the other
  sign-in, since it cannot read the old one. The pool pauses only when every sign-in is at its limit; the scheduled
  restart goes to the earliest reset among them.
- **A lost login is handled the same way:** that sign-in is skipped, the run goes to another sign-in, and the Inbox
  gets an item asking the person to sign in again on that sign-in. The pool pauses only when no sign-in is usable.
- **"Sign in with another account" becomes "Add a sign-in".** It creates a new config folder, gives it a name and
  opens the Claude Code login in it, leaving the existing sign-ins as they are. The person can sign in again on one
  sign-in and can remove a sign-in.
- **Slots and concurrency do not change.** The same slots share the sign-ins; a sign-in is not a slot.
- Each sign-in must be the person's own subscription. Keeping the provider's terms of use is the person's
  responsibility; Autopilot does not check it.

## Consequences

Good: with two subscriptions the pool keeps running while one of them is at its limit, and both are used, not one
after the other. No new source of usage data is needed: the limit message Claude Code already prints is enough.
A computer with one sign-in behaves exactly as today.

Bad:

- Run records gain the name of the sign-in that ran them, so a cost, a limit or a failure can be traced to it. The
  pause banner, the Inbox and the account page show the state of each sign-in instead of one.
- The doctor checks each sign-in (signed in, reachable, the folder exists) instead of one login.
- A run restarted on another sign-in after a limit repeats the work it had done; a resumed run loses its stored
  conversation in that case.
- Sign-ins are only as separate as their config folders: anything a person puts in one folder's settings (plugins,
  MCP servers, hooks) applies only to runs on that sign-in. Autopilot already passes its own MCP config and hook to
  each run, so its own behaviour is the same on every sign-in.
- `pool.budget.stopAtUsagePercent` stays without effect: nothing feeds `PoolRunner.UsagePercent`, and this decision
  does not add a usage source. Whether to wire it per sign-in or remove it is a separate decision.

## Alternatives considered

- **Switch the single login by hand (today).** One subscription idles while the other is at its limit, and a person
  must be there to switch. That is what this decision fixes.
- **Choose the sign-in by usage percent or tokens used.** There is no reliable source of the remaining usage of a
  subscription, it is more to build, and round robin plus the limit message already uses all subscriptions.
- **One pool per machine, on several machines, one account each.** That is a distributed system: a shared database,
  locks on tasks, and two writers to the integration branch. Far more than two subscriptions need.
- **A Docker container per account.** More setup for the person, and only on systems where Docker runs. Isolation of
  agent runs is a separate question and is not needed to use two subscriptions.
- **API keys instead of subscriptions.** ADR 0003 keeps agent runs on subscriptions and removes API key variables
  from their environment.

## Delivery

Part 1 (this decision accepted with it): the workspace list (`claude.signIns` in the workspace settings), the
`autopilot sign-in list|add|remove` commands and one doctor line per sign-in, each checked by a real call in that
sign-in's folder. Agent runs still use the one default sign-in. Taking sign-ins in turn, the limit handling per
sign-in and the "Add a sign-in" page follow in later parts. The change touches `ClaudeAuth.cs` (a risk path), so a
person reviews the whole pull request.

Part 2 (task 848): every agent run takes the next sign-in in turn. The turn is one row in the workspace database
(`claude_sign_in_turn`, an additive script); no sign-in added means the default sign-in, as before. A new agent session
fixes its sign-in before it starts and stores the name in the run checkpoint, so a resumed session runs on the sign-in that
started it. The run record (`agent_runs.sign_in`, added in place like the other result columns, D-030) names the sign-in, and
the run log of the task page shows it. The limit handling per sign-in and the "Add a sign-in" page are still to come.

Part 3 (task 849): the runner takes a sign-in out of the rotation on a usage limit (until the reset time it parses, one hour
when none is given) or a lost login (until a person signs in again: Resume of the pool, or a doctor check that finds it signed
in, clears it). The state is the additive table `claude_sign_in_out`. A run that was not resuming starts again at once on
another sign-in; a resumed run starts a new session on another sign-in (pipeline), as this decision says. The pool pauses only
when every sign-in is out, until the earliest reset. The Inbox shows one item per signed-out sign-in. No file `ClaudeAuth.cs`
was changed: both cases come from the existing failure classification.
