---
title: How schedules run (the Automations tab)
sources: [762, 788]
---
# How schedules run (the Automations tab)

An automation is a prompt with a trigger: a time (`repeat` daily, weekdays or days), a single date (`repeat` none) or
an event of the project. The decision is D-073.

## One run

- `autopilot schedule on <id>` installs one OS scheduler job per schedule, named `Autopilot <project> schedule <id>`
  (Task Scheduler on Windows, crontab elsewhere). The job runs `autopilot schedule run <id> --project <key> --scheduled`.
  A `--scheduled` start on a day the repeat does not include does nothing; a second one while a run is going prints
  `already running` and exits 0.
- The run is one headless Claude Code run in the project's repository folder: no worktree, no gate, no merge, no PR. The
  prompt is the schedule's prompt, unchanged; only an event's facts, or why and next step, go above it.
  `--permission-mode dontAsk` stays.
- Tools: Read, Grep, Glob, Bash, Write, Edit, Skill, and the MCP servers picked on the schedule. The path guard allows the
  repository folder and the schedule's extra write folders; everything else is denied.
- It stops after the schedule's time limit (default 45 minutes); a stopped run counts as failed.
- On Linux and macOS the crontab line carries PATH and DOTNET_ROOT of the installing shell through `env 'PATH=...'
  'DOTNET_ROOT=...' <command>`, so `claude` in `~/.local/bin` and a .NET in `~/.dotnet` are found with cron's short PATH.
  The user's own crontab lines (environment lines, comments, jobs) are never changed. The systemd unit of `autopilot ui
  install` carries the same two variables as `Environment=` lines. Old lines and units are not rewritten: run
  `autopilot ui install` and `autopilot schedule reinstall --project <key> --yes` again.

## A stored schedule with no job (issue 1012)

After a workspace moves to another computer, the schedules are still in the database but the system's scheduler has no job
for them. `autopilot doctor` prints a Warn line "schedule not installed" for each of them, naming the project: the night
schedule (`ScheduleService.HasPlan`, job `autopilot-<key>` or the legacy name) and each prompt schedule that is on (job
`Autopilot <key> schedule <id>`). A schedule a person turned off and an event automation are never reported. The fix text is
`autopilot schedule reinstall --project <key> --yes`; the project card on the home page shows the same warning
(`missingSchedules`, `reinstallCommand`), also when no pool runs.

`autopilot schedule reinstall` lists every schedule that is on with "installed" or "NOT installed". Without `--yes` it stops
there. With `--yes` it installs only the missing jobs, with the current program path in the command (the stored night plan
keeps its options; its stored plan and last start are not changed), and never changes a schedule's on/off flag. Code:
`MissingSchedules` in `src/Autopilot.Core/Scheduling`.

## Where things are

- Schedules and runs are in the workspace database (tables of `PromptScheduleStore`, per project).
- The log of a run is a file under `schedule-runs` in the project's workspace folder; the page opens it from the run list.
- Cost is the CLI's `total_cost_usd` (an API-price equivalent), shown as `$0.00`. The summary is the final text, first 2000
  characters.

## Needs a look

A run needs a look when it failed or was stopped at the time limit. A done run needs one only when the first non-empty
line of its final text starts with `blocked`, `stopped`, `halted`, `остановлен` or `остановил` (ignore case; leading
markdown such as `**`, `-` or `#` is skipped). The same words later in the report do not count. A prompt that wants a
person must therefore tell the agent to start its answer with `blocked`. The tab lists such rows first.

Such a run also reaches the Inbox: one item per schedule ("Schedule <name> stopped: <first line>", kind `schedule`, linked to
the schedule). `ScheduleInbox.Entries` reads the latest finished run, so a second failure adds no second item and the next
done run closes it.

## The tab

`GET/POST/PUT/DELETE /api/projects/{key}/schedules`, `/{id}/on`, `/off`, `/run`; writes need `X-Autopilot-Request: 1`. The
page reads again every 10 s while a run is running (`js/automations.js`).

The look is the shared base (D-088, `look-base.md`): the Pool page's header (h1, state chips, scheduler hint, live
indicator, New schedule), the list in a `.panel` with the `.sort-head` column row, the Pipeline's side panel (`.rp-head`,
`.xbtn`, `h4.sec` Runs) and only `.bt` buttons, one primary per view. The form shows Trigger and then only that trigger's fields (D-090): a schedule
Repeats, At and Days for "days of the week"; once Date, At, Why and Next step; an event the event and, for "a task gets a
label", the label. `sync()` in `panel()` shows and hides them; `body()` sends repeat `none` for once and an empty
`eventKind` to turn an event trigger off. Parts that may be missing (the import banner, the
side panel) go through `put` of dom.js, never the browser's `append`, which prints "null". `AutomationsPageTests`
checks the buttons and the empty state.

## The Autopilot CLI in a run (task 762, D-109, ADR 0055)

A run's shell commands are `git status`, `git diff`, `git log` and the implementer's list, plus nine Autopilot commands,
and the path guard keeps file tools in the repository (the workspace files are read through the CLI, not directly).

- Allowed, for scheduled runs only, each as `autopilot ... --project <key>` with the schedule's own key:
  `task list`, `task show`, `task comment`, `task close-merged`, `list`, `pool status`, `runs`, `intake github`, `stats`.
  Not allowed: `pool run`, `task close <id>`, anything that merges, deletes or changes settings.
- The child has the running build's folder first on PATH, so `autopilot` is the build of the UI, plus `AUTOPILOT` (full
  path of the program) and `AUTOPILOT_WORKSPACE` (workspace root).
- The project is fixed by the tool policy: a command matches only with the line's `--project <key>`. A second
  `--project`, `--project=other`, any `--workspace` and a command with no `--project` are denied. `$`, quotes, chaining and
  redirection are denied as for every shell command.
- The implementer role has none of these commands (`ScheduledPromptRunner.CliCommands`, added only for scheduled runs).
  Without a build folder, project key and workspace the run has no autopilot command.
- Code: `ScheduledPromptRunner.CliCommandsFor`; tests in `PromptScheduleTests`. Tasks 763-766 are the automations that use it.

## The process review (task 788, D-111, ADR 0057)

The automation `process-review` ("Daily process review") reads how the pool and its tasks went in the last 24 hours and
writes tasks with the label `process-improvement`. Its prompt is `docs/schedules/process-review.md`.

- On top of the list above, a scheduled run may call `pool decisions` and `pool parked` (reads) and three lines with a fixed
  option: `task add --label process-improvement`, `pool add --require-label process-improvement` and
  `pool move --require-label process-improvement`, each after `--project <own key>`. A second `--label` or
  `--require-label` is denied. `pool add` and `pool move` print a message and change nothing when a task lacks the label.
  `pool remove`, `pause`, `resume`, `unpark`, `clear` and `run` are denied.
- A title or comment is given as plain words (no quotes in a scheduled run's shell commands); a body goes through
  `--body-file` with a scratch file in the repository folder.
- File tools read the project's own `out` folder (`out/runs/<task>/`, the pool run log) through `ReadOnlyFolders`; a write
  there, and any read of another project's folder, is denied. Code: `ToolPolicyEvaluator`, `ScheduledPromptRunner`.
- How to turn it on: on the Automations tab of dev-autopilot, create or open `process-review`, paste the text below the line
  of `docs/schedules/process-review.md` as the prompt, set model Opus 5.5, repeat every day, at 07:00, time limit 30 minutes,
  and switch it on (`autopilot schedule on process-review --project dev-autopilot`). Check with Run now.

## The pool run report (task 764)

The automation "Pool run report" writes a short report when a pool run finishes: tasks merged, parked and failed (number
and title), the cost of the run, and what waits for a person. It reads only `pool status`, `runs` and `task list` of its
own project, which the tool policy already allows. Its prompt is `docs/schedules/pool-run-report.md`, and the same text is
the template "Pool run report" on the Automations page (`TEMPLATES`; `templateFill` also returns its event, model and time
limit).

- When something waits for a person the first line starts with `blocked`. That matches the existing needs-a-look rule, so
  `ScheduleInbox` shows one Inbox item; no Inbox code was added.
- How to turn it on: on the Automations tab of dev-autopilot, pick the template "Pool run report" (or create
  "Pool run report") with trigger "On an event", the event "a pool run finishes", model Sonnet 5.5 and 15 minutes. Save,
  switch it on and check it with Run now.
- Expected cost: $0.2-0.4 a run.

## Comments on closed issues

The automation `closed-issue-comments` ("Closed issue comments") reads new comments on recently closed GitHub issues once a
day and files a labelled issue for each comment that reports something new; the GitHub intake then imports it as a task.
It is a prompt, not intake code: comments that need a person's judgment (a new bug, a correction, thanks) are sorted by the
agent. Its prompt is `docs/schedules/closed-issue-comments.md`.

- It uses only its own extra commands (`--allow-command`, ADR 0171): `gh search issues` and `gh issue list` on this
  repository, `gh issue view`, and `gh api repos/<owner>/<repo>/issues --input closed-issue-comment.json` to create an issue.
  It never comments on, reopens or closes an issue.
- The first line of each filed issue links the comment; the comment id in that link is how the next run skips it.
- Shell arguments may not contain `:`, so the recent closed issues come from `gh search issues --sort updated`, not from a
  `sort:` search qualifier.
- Expected cost: under $0.1 a run.

## GitHub intake (built-in, #891)

The GitHub issue intake is a built-in automation (`github-intake`), not a prompt: it runs Autopilot's own code every
`intake.github.intervalMinutes`, whether or not the pool runs. It exists while `intake.github.enabled` is on. It imports
issues, triages the new and the untriaged `from-github` tasks within the daily agent-run budget, lets the pool master decide
pool entry in Autopilot mode (with Undo), and writes its summary to the run list of the Automations page (no Inbox item unless the run fails, ADR 0112). See
`docs/GITHUB-INTAKE.md` and ADR 0101. The older prompt template "GitHub intake" (`docs/schedules/github-intake.md`) only runs
the import and is not needed when the built-in one is on.

## Why imports start off

Importing from the Claude app is a one-time copy. The Claude app task keeps running until the person turns it
off there, so an imported schedule starts off and nothing runs twice.

## The Claude app mirror

Below the table, "Claude app tasks" lists the tasks of `.claude/autopilot-runs/automations.json` that are not
imported yet, read only: schedule, on or off, next run, the last 10 runs and the last summary. Opening the tab never
writes to the export. Every field is optional and a few alternative names are read; a field the export lacks shows as
"not in the export", and a task without runs says "no runs in the export". An export older than 2 days (by its
`exportedAt`, else by the file's modified time) shows a note.
