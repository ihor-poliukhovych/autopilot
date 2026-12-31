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

- `.mcp.json` in the root of the repository is one of `MergeGate.ProtectedPaths`: the file tools and `git rm` refuse it, and the
  gate rejects a change that touches it. In the extra write folders of a schedule the file tools refuse every `.mcp.json`. A person
  edits the file.
- `ScheduledPromptRunner` reads the file before the agent run and compares it after the run, however the run ended. A file that
  changed, whatever changed it, is put back; the changed one is kept in the run's folder, and the run's summary says so first.
- A server of the repository's file that refers to a variable with a prefix of `ChildEnvironment.NeverPassedPrefixes` in its command,
  arguments or `env` block is left out, and the run's log, the web page and `autopilot doctor` say why. The project's own `.mcp.json`
  (ADR 0280), which agents can neither read nor write, may still use such a variable.
- The check of `autopilot doctor` starts a server with the allow-listed environment that a `claude` process gets, plus the server's
  own `env` block.

## Consequences

- Good: a run does not choose a command that a later run starts.
- Bad: a task that should add a server to `.mcp.json` needs a person for that file.
- Bad (breaking): a server in the repository's file that uses, for example, `${AUTOPILOT_ADO_PAT}` is left out after the update. Move
  the server to the project's own `.mcp.json`, or put the value in a variable with another name.
- Bad: a person's edit of the file, or a `git pull`, during a scheduled run is put back too; the edit is in the run's folder.
- Bad: a server that relied on an inherited variable in `doctor` now shows a warning there. A run gives it only what its `env` names.

## Alternatives considered

- Hold the change for a person (`NeedsPersonPaths`) instead of rejecting it: the gate does not run for a schedule, so the file
  would stay writable there.
- Protect the file only when a server of it is listed: the list can be made later, when the file is already changed.
