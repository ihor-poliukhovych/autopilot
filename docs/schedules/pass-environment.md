# A schedule's own environment variables

A scheduled agent run starts from the allow-list of `ChildEnvironment`, so it does not see `DBUS_SESSION_BUS_ADDRESS` or
`XDG_RUNTIME_DIR`. On Linux a schedule that needs the login keyring (`secret-tool`, a credential manager that keeps its token
there) or `systemctl --user` then fails with "Cannot autolaunch D-Bus without X11 $DISPLAY", although the same job works
from cron. The decision is ADR 0334.

## The setting

One prompt schedule can name extra environment variables, stored as names only in `prompt_schedules.pass_environment` (a
JSON list; empty means the same environment as before). They reach the agent of that schedule only, for that run: not
another schedule's agent, not the pool's agents, not a build or test command. The rules of the project setting
`passEnvironment` apply, and `ANTHROPIC_*` and `AUTOPILOT_*` are never passed. The two variables are not on the general
allow-list.

Warning: the named variables can give the agent access to the login keyring and the user's session bus, with all their
secrets. Set them only for a schedule whose prompt you trust.

## Who sets it

Only a person:

- `autopilot schedule pass-env <id> DBUS_SESSION_BUS_ADDRESS XDG_RUNTIME_DIR` sets the list (it replaces the old one);
  `autopilot schedule pass-env <id> --clear` empties it. A name that is not a variable name (`NAME=value` included) or that
  starts with `ANTHROPIC_` or `AUTOPILOT_` is refused with a message and nothing changes.
- The field "Environment variables only this schedule's agent gets" in the schedule editor on the Automations page.

No scheduled run may call the command: it is not on `ScheduledPromptRunner.CliCommands` or in any role's `allowedCommands`.

## The hint

When the summary or the log of the schedule's last run contains "Cannot autolaunch D-Bus without X11 $DISPLAY", the
Automations page shows a hint under the editor and `autopilot schedule show <id>` prints it. It names this setting and the
two variables. Such a run is still stored as "done" when the agent reports it so: read the hint, not the state.
