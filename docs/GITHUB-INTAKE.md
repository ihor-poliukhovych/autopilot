# GitHub issue intake

Bugs and ideas sent through the app's "Report a bug or share an idea" end up as GitHub issues.
The intake turns the open ones into tasks in the project's Inbox, so nobody has to copy them by hand.
The import is safe: it only reads GitHub. Imported tasks are triaged by the intake automation; a task joins the pool only when Autopilot mode and the pool master decide it ([ADR 0101](adr/0101-the-github-intake-is-a-built-in-automation-not-a-part-of-the-pool-loop.md)).
The one write to GitHub is [closing the issue after the merge](#closing-the-issue-after-the-merge), off by default.

## Setting

`intake.github` in `autopilot.json` (also the "GitHub issues" block of Settings, section "Tasks and tracker"):

| Key | Default | Meaning |
| --- | --- | --- |
| `enabled` | `false` | Off until you switch it on. |
| `repository` | none | `owner/name`. Required when the intake is on. |
| `labels` | `["bug", "enhancement"]` | An issue with any of these labels is taken in. |
| `intervalMinutes` | `30` | How often the automation runs (5 to 1440). The Settings page offers 15, 30 and 60. |
| `closeOnMerge` | `false` | Comment on the issue and close it after its task is merged to main. |
| `autoQueue` | absent (acts as `master`) | `off`: nothing joins the pool. `agent-ready`: every task triaged agent-ready joins the end of the pool (with Undo), while the project-level `autoQueue.enabled` is true and its risk is at most `autoQueue.maxRisk`. `master`: the pool master decides, in Autopilot mode ([ADR 0116](adr/0116-intake-github-autoqueue-is-a-per-source-key-the-project-autoqueue-guards-it.md)). The run summary names the queued tasks and why others were not. |

## What it does

```powershell
autopilot intake github --project <key> --once
```

- Lists the open issues with the configured labels (never pull requests) and creates one task for each.
- The task title is the issue title. The body starts with `From GitHub issue owner/repo#N: <link>`, followed by the issue text quoted line by line.
- Labels are set by Autopilot, never by the issue: `from-github`, and `bug` when the issue has the `bug` label, otherwise `idea`.
- The task keeps the external id `github:owner/repo#N` and the link to the issue. This is how a repeat run knows an issue was imported:
  it creates nothing, and it never overwrites a task a person edited. It is the same path as the tracker import (`LocalTaskService.Import`).
- Every new task is an ordinary Inbox task, triaged by the automation (see below).
- The task page shows a "GitHub #N" link to the issue, and the task stays editable.
- An open issue with none of the configured labels is never imported by a run, because anyone can open an issue in a public
  repository. The report names it in its first line (`... 2 open issues skipped: no configured label (#891, #893)`, also in
  a "Nothing new" report). Each new one gets one Inbox card with **Import** and **Ignore** (ADR 0279). Import is a person's
  click and makes the task like any other import (same external id, labels and sanitised text; a second import makes no
  duplicate). Ignore ends the card for good. A run never makes a second card for the same issue; the shown and ignored
  issues are kept in the workspace table `skipped_issues`.
- Settings shows the last check (time, the new tasks, how many were already imported) and a "Check now" button.
- The "Check now" button starts the automation below once.

## The automation

With `enabled` on, the project has the built-in automation "GitHub issue intake" (`github-intake`) on the Automations page,
with its own job in the operating system's scheduler every `intervalMinutes`. It runs whether or not the pool runs. Saving
the setting creates it; switching it off, in Settings or on the Automations page, stops it (both are one switch).

Each run, started as `autopilot schedule run github-intake`:

1. Imports the open issues as above (`autopilot intake github --once` is the same import alone).
2. Triages every new task and every earlier `from-github` task that is not triaged or whose text changed. A task that is
   triaged and unchanged is not triaged again. Every triage takes one agent run of the pool's daily budget
   (`pool.budget.maxAgentRuns`); when it is used up the run stops and the rest waits for the next run.
3. In Autopilot mode with the pool master on, the master decides for each agent-ready task whether it goes into the pool, once
   per task, under the same decision limit and rules as its other decisions. Each decision shows in the Inbox decisions with
   Undo. With the mode off nothing joins the pool and the agent-ready tasks wait in the Inbox for a person.
4. Writes a summary (issues read, tasks created, triage verdicts, tasks put into the pool). The run, its cost and its
   summary are in the run list of the Automations page; a successful run adds nothing to the Inbox. A run that fails
   still shows in the Inbox with its error (ADR 0112).

The pool loop does not check GitHub any more.

## How it reads GitHub

- With the `gh` CLI you are signed in with, run through the process runner with the arguments passed as a list (`gh issue list --repo ... --json ...`).
- If `gh` cannot be started, with the public REST API, for a public repository, with no token.
- No token or secret is stored. The repository name and the labels are checked against a strict pattern before they reach any command.
- Review comments and red checks of the final pull request are a different, separate path, off by default: [Review comments and red checks on the final PR](POOL.md#review-comments-and-red-checks-on-the-final-pr-adr-0200-off-by-default) (ADR 0200).

## Closing the issue after the merge

`closeOnMerge` is off by default. When it is on, the issue of a task is closed as soon as the task is closed because its
work reached main: the pool's release check, the built-in released check (every `schedule tick` and right after `pool integration merge`, no agent run), `autopilot task close-merged --yes` and the "Close tasks that are already
merged" button of the Tasks page all do it, through `MergedTaskCloser`. The pull request link is the final pull request
of the current integration branch (`pool integration`); a task closed without that link leaves its issue open and
the task history says so. The task is closed either way: a GitHub failure never stops it.

- Only with `closeOnMerge: true`, and only for a task whose external id is `github:<repository>#N` of the configured repository.
- It reads the state first (`gh issue view`). A closed issue is left alone.
- It is idempotent: a second run, or a second path closing the same task, writes nothing more.
- Otherwise it posts `Done in <PR link>, merged to main.` and closes the issue as completed, with your `gh` sign-in. No token is read or stored.
- The task history gets "GitHub issue #N commented and closed"; after that it never writes again.
- If `gh` is missing, fails or times out, the task history gets one line and the work goes on. When the comment was
  posted but the close failed, a later run only closes.
- Without an `http(s)` link to the pull request nothing is written.
- `closeOnMerge` also comments on the issue when the task's pull request is opened: `Work started: <PR link>.` (ADR 0213). Same
  rules: fixed text, once per task, your `gh` sign-in, a failure is one history line. A `sync.writeBack.events.pull-request`
  rule of your own replaces it.
- A task whose triage failed (a usage limit included) is triaged again on the next intake run, and a task the intake queued
  starts a pool run when none is alive and no person paused the pool (ADR 0204).

## Issue text is untrusted

Anyone can write an issue. Its text is kept as data and is never run or followed:

- HTML comments, link-reference comments (`[//]: # (...)`) and hidden elements (`hidden`, `display:none`, ...) are removed.
- Zero-width, bidirectional and other invisible characters are dropped.
- The title is cut to 200 characters and the text to 8000, with a note when it was cut.
- Every line of the issue text is quoted (`> `), so no line can act as a task field (for example a `Paths:` line).
- The task's labels, link and state come from Autopilot, not from the issue.

## Not built yet

- Adding a task to the pool by itself from a trusted author without the master (the master decides in Autopilot mode only).
- The task 589 source (`issues.github`, a label that means "implement this", a trusted-author list, labels set while work runs, a token) is a different design and is not replaced by this intake.
