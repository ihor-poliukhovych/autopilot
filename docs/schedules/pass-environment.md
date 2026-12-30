# A schedule's own environment variables

A scheduled agent run starts from the allow-list of `ChildEnvironment`, so it does not see `DBUS_SESSION_BUS_ADDRESS` or
`XDG_RUNTIME_DIR`. On Linux a schedule that needs the login keyring (`secret-tool`, a credential manager that keeps its token
there) or `systemctl --user` then fails with "Cannot autolaunch D-Bus without X11 $DISPLAY", although the same job works
from cron. The decision is ADR 0334.

## The setting

One prompt schedule can name extra environment variables, stored as names only in `prompt_schedules.pass_environment` (a
JSON list; empty means the same environment as before). They reach the agent of that schedule for that run, and so
everything that agent starts: it hands its environment to every command it runs, `dotnet build` and `dotnet test` of
repository code included, and it may hand it to the MCP servers of the `.mcp.json` it is given. It can write in the
repository. They do not reach another schedule's agent, the pool's agents, or the gate and the build, test and setup commands
that Autopilot itself starts (a test checks that). The rules of the project setting `passEnvironment` apply: `ANTHROPIC_*`
and `AUTOPILOT_*` and the project's `apiKeyVariable` are never passed. The two variables are not on the general allow-list.

Warning: the named variables can give this schedule's agent, everything it starts and the repository code it builds or runs
access to the login keyring and the user's session bus, with all their secrets. Trust the prompt and the repository code, not
only the prompt.

The setting passes on only what Autopilot itself has. A run started by cron gets a variable only when the crontab sets it
(cron's own environment has no session bus either).

A schedule with an event trigger cannot have the setting, and a schedule that has it cannot get an event trigger: the
prompt of such a run carries text that others wrote.

## Who sets it

Only a person:

- `autopilot schedule pass-env <id> DBUS_SESSION_BUS_ADDRESS XDG_RUNTIME_DIR` sets the list (it replaces the old one);
  `autopilot schedule pass-env <id> --clear` empties it. A name that is not a variable name (`NAME=value` included) or that
  starts with `ANTHROPIC_` or `AUTOPILOT_` is refused with a message and nothing changes.
- The field "Environment variables only this schedule's agent gets" in the schedule editor on the Automations page.

No scheduled run may call the command: it is not on `ScheduledPromptRunner.CliCommands` or in any role's `allowedCommands`.
Code that runs as the same user can still write the workspace database file or call the local site; this was so before.

## The hint

When the summary or the log of the schedule's last run contains "Cannot autolaunch D-Bus without X11 $DISPLAY" (the text
comes from the output of the run, not from a check of the cause), the Automations page shows a hint under the editor and
`autopilot schedule show <id>` prints it, while the schedule does not name both variables. The page reads the log only for a
failed or blocked last run. The hint names this setting and the variables. Such a run is still stored as "done" when the
agent reports it so: read the hint, not the state.
