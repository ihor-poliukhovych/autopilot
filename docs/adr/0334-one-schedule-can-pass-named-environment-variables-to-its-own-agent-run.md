# 0334. One schedule can pass named environment variables to its own agent run

## Status

accepted

## Date

2026-12-30

## Context

Issue 1338. A prompt schedule that needs the login keyring or the user's systemd failed on Linux although cron gave it the
right environment. The agent process gets only the allow-list of `ChildEnvironment`, and `DBUS_SESSION_BUS_ADDRESS` and
`XDG_RUNTIME_DIR` are not on it (version 1.1.77: `secret-tool` said "Cannot autolaunch D-Bus without X11 $DISPLAY", a
keyring credential manager asked for a sign-in, `systemctl --user` could not connect). The runs were still shown as
"done". The project setting `passEnvironment` would fix it but is too wide: every agent of the project and its build and
test commands would reach the keyring with all its secrets.

## Decision

- A prompt schedule has a list of environment variable names, `prompt_schedules.pass_environment` (TEXT NULL, a JSON list
  of names; NULL or empty means the same environment as before). Migration 050 added the column (pull request 1138,
  approved by a person); this change adds none. Only names are stored, never values.
- `ScheduledPromptRunner` puts the names on `AgentRunRequest.PassEnvironment`. `ClaudeCodeRunner` adds them to the
  project's `passEnvironment` for that one run, through the same `ChildEnvironment` rules. `ANTHROPIC_*` and `AUTOPILOT_*`
  are never passed, and the project's `apiKeyVariable` is refused when the list is saved and left out when the run starts.
- **Who gets the variables.** This one schedule's agent, **everything that agent starts**, and the repository code it builds
  or runs. The agent hands its environment to every command it starts, `dotnet build` and `dotnet test` of repository code
  included. It may hand it to the MCP servers of the project's `.mcp.json` it is given, and it can write in the repository.
  So the person must trust the schedule's prompt and the repository code, not only the prompt. What stays true: other
  agents, other schedules, and the gate and its build, test and setup commands that Autopilot itself starts never get the
  variables (a test checks it).
- The setting passes on only what Autopilot itself has. A run started by cron gets a variable only when the crontab sets it.
- `DBUS_SESSION_BUS_ADDRESS` and `XDG_RUNTIME_DIR` are not added to the general allow-list.
- A schedule with an event trigger cannot have the setting, and a schedule that has it cannot get an event trigger: the
  prompt of such a run carries text that others wrote (task titles, issue text). A run also ignores the list then.
- Only a person sets the list: `autopilot schedule pass-env <id> NAME...` (`--clear` empties it), `schedule add` does not
  take it, and the Automations page. Both say in plain words that the variables can give the agent, what it starts and the
  repository code it runs access to the login keyring and the user's session bus with all their secrets. The list is
  checked when saved: a name that is not a variable name (a value such as `NAME=x` included) or that starts with
  `ANTHROPIC_` or `AUTOPILOT_` is refused with a message and nothing changes. No command that sets the list is on
  `ScheduledPromptRunner.CliCommands`, `LabelledCliCommands` or a default role's `allowedCommands` (a test asks the real
  command policy), so an agent run cannot change it through the CLI. Limit: code that runs as the same user can still
  write the workspace database file or call the local site; this was so before this change and is not made worse by it.
- When the summary or the log of a schedule's last run (the log is read only for a failed or blocked last run) contains
  "Cannot autolaunch D-Bus without X11 $DISPLAY", the Automations page (`environmentHint`) and `schedule show` print a
  hint, only while the schedule does not name both variables yet. The hint says the message comes from the output of the run.

## Consequences

Good: a schedule that needs the keyring or the user bus gets exactly that, and no other agent or gate command does.

Bad: a person who sets the two variables gives that schedule's agent, everything it starts and the repository code it
builds or runs the keyring's reach. The warning is on the page and in the command's output; the choice stays with the person.

## Alternatives considered

- Add the two variables to the allow-list: every agent and every build command would reach the keyring.
- Use the project's `passEnvironment`: the same width.
- Keep the list in a file: it would not be next to `allowed_commands` and the other settings of the schedule.
