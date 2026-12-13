# 0169. The deployed check reads the commit an environment runs through the project's command

## Status

accepted

## Date

2026-12-13

## Context

Task 1051 (issue #562). Verify (ADR 0158, `verify.environments`) is two labels a person sets by hand. Nothing says that a
merged task's code is already running on dev or prod. Autopilot does not deploy, but the project can tell it which commit is live.

## Decision

- `verify.deployedCommitCommand` is an optional map keyed by environment (`"dev"`, `"prod"`). Each value is the command as a list
  of arguments; the command prints the deployed commit. `verify.environments` stays a list of strings. `ConfigLoader` reports an
  unknown key and an empty argument list. The decision of the pool master was a separate map, not a change of the type of an existing field.
- `schedule tick` runs a built-in deployed check (`DeployedCheck`, no agent run) after the released check. For each configured
  environment it runs the command (no shell, working directory is the repository, two minutes limit) and reads the first output
  line, which must resolve to a commit of the repository.
- A merged task (it has a `released` event with a commit) that does not have `verified:<env>` and whose merge commit is the
  deployed commit or its ancestor gets the label `deployed:<env>` and a history line "Deployed on <env> as <short commit>". Once only.
- A failing or timed-out command, or output that is not a commit of the repository, writes one line and changes no task.
- The check never sets or removes `verified:*` labels and never calls an environment except through the project's command.
- The last commit read and the time are kept per environment in `deployed-commits.json` in the project's workspace folder and
  returned by `GET /api/projects/{key}/settings/deployed`. The Verify chip of an environment shows "deployed" while its label is on
  and the environment is not verified.
- A project without the map runs nothing and shows nothing new.

## Consequences

Good: Verify can start by itself once the change is live; existing `autopilot.json` files keep working.

Bad: the command runs as the user of the tick with the project's rights; it is project code, like the gate commands. A deployed
commit that was never fetched is "not a commit of the repository" until the next fetch.

## Alternatives considered

- Turn `verify.environments` into a list of objects with a command: changes the type of an existing field, harder to undo.
