# 0337. Agents do not change the repository's .mcp.json

## Status

accepted

## Date

2026-12-31

## Context

A project (the `mcp` setting) or a schedule can list servers of the repository's `.mcp.json` (ADR 0174). Autopilot then starts the
command written there for later runs, and `autopilot doctor` starts it as a check. The file is configuration that decides what
runs on the computer, like `.autopilot/**`, but it was an ordinary file for an agent whose writable paths cover the root of the
repository. A schedule works in the project's main folder, where no merge gate follows.

Two more things differed from how Autopilot starts any other child (`ChildEnvironment`): the `env` block could refer to
`ANTHROPIC_*` and `AUTOPILOT_*` variables, and the check of `doctor` gave the server the whole environment of the terminal.

## Decision

- `.mcp.json` in the root of the repository is one of `MergeGate.ProtectedPaths`: the file tools and `git rm` refuse it for every
  role, and the gate rejects a change that touches it. A person edits the file.
- In an `env` block, a reference to a name with a prefix of `ChildEnvironment.NeverPassedPrefixes` counts as unset: it takes its
  default, else an empty value. The run variables of ADR 0282 are written by Autopilot and stay. `autopilot doctor` names such a
  reference.
- The check of `autopilot doctor` starts a server with the allow-listed environment plus the project's `passEnvironment` and the
  server's own `env` block.

## Consequences

- Good: an agent cannot use the file tools to choose a command that a later run starts.
- Bad: a task that should add a server to `.mcp.json` needs a person for that file.
- Bad: a server that relied on an inherited variable in `doctor` now shows a warning there. A run never gave it that variable.
- This covers the file tools and the merge gate, not what a command that an agent may run writes.

## Alternatives considered

- Hold the change for a person (`NeedsPersonPaths`) instead of rejecting it: the gate does not run for a schedule, so the file
  would stay writable there.
- Protect the file only when a server of it is listed: the list can be made later, when the file is already changed.
