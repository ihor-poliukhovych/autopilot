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

## Where things are

- Schedules and runs are in the workspace database (tables of `PromptScheduleStore`, per project).
- The log of a run is a file under `schedule-runs` in the project's workspace folder; the page opens it from the run list.
- Cost is the CLI's `total_cost_usd` (an API-price equivalent), shown as `$0.00`. The summary is the final text, first 2000
  characters.

## Needs a look

A run needs a look when it failed, or when its final text matches `\b(stopped|halted|blocked)\b|остановлен|остановил`
(ignore case). The tab lists such rows first.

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

## What a run cannot do yet

A run's shell commands are `git status`, `git diff`, `git log` and the implementer's list, and the path guard keeps it in
the repository. So it cannot call the Autopilot CLI (`autopilot task list`, `close-merged`, `intake github`) or read the
workspace (POOL-REPORT.md, research reports). The `autopilot` on PATH may also be an older global tool. Task 762 adds a
fixed list of Autopilot commands for scheduled runs; tasks 763-766 are the automations that need it.

## Why imports start off

Importing from the Claude app is a one-time copy. The Claude app task keeps running until the person turns it
off there, so an imported schedule starts off and nothing runs twice.
