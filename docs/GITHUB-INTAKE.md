# GitHub issue intake

Bugs and ideas sent through the app's "Report a bug or share an idea" end up as GitHub issues.
The intake turns the open ones into tasks in the project's Inbox, so nobody has to copy them by hand.
The import is safe: it only reads GitHub, and nothing it imports joins the pool by itself.
The one write to GitHub is [closing the issue after the merge](#closing-the-issue-after-the-merge), off by default.

## Setting

`intake.github` in `autopilot.json` (also the "GitHub issues" block of Settings, section "Tasks and tracker"):

| Key | Default | Meaning |
| --- | --- | --- |
| `enabled` | `false` | Off until you switch it on. |
| `repository` | none | `owner/name`. Required when the intake is on. |
| `labels` | `["bug", "enhancement"]` | An issue with any of these labels is taken in. |
| `intervalMinutes` | `30` | How often the pool loop looks (5 to 1440). The Settings page offers 15, 30 and 60. |
| `closeOnMerge` | `false` | Comment on the issue and close it after its task is merged to main. |

## What it does

```powershell
autopilot intake github --project <key> --once
```

- Lists the open issues with the configured labels (never pull requests) and creates one task for each.
- The task title is the issue title. The body starts with `From GitHub issue owner/repo#N: <link>`, followed by the issue text quoted line by line.
- Labels are set by Autopilot, never by the issue: `from-github`, and `bug` when the issue has the `bug` label, otherwise `idea`.
- The task keeps the external id `github:owner/repo#N` and the link to the issue. This is how a repeat run knows an issue was imported:
  it creates nothing, and it never overwrites a task a person edited. It is the same path as the tracker import (`LocalTaskService.Import`).
- Every new task is an ordinary Inbox task. Triage looks at it first; a person decides what goes to the pool.
- The task page shows a "GitHub #N" link to the issue, and the task stays editable.
- Settings shows the last check (time, the new tasks, how many were already imported) and a "Check now" button.
- While the pool runs, the pool loop runs the same check every `intervalMinutes`. When the pool is not running, nothing checks.

## How it reads GitHub

- With the `gh` CLI you are signed in with, run through the process runner with the arguments passed as a list (`gh issue list --repo ... --json ...`).
- If `gh` cannot be started, with the public REST API, for a public repository, with no token.
- No token or secret is stored. The repository name and the labels are checked against a strict pattern before they reach any command.

## Closing the issue after the merge

`closeOnMerge` is off by default. When it is on, the issue of a task is closed as soon as the task is closed because its
work reached main: the pool's release check, `autopilot task close-merged --yes` and the "Close tasks that are already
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

## Issue text is untrusted

Anyone can write an issue. Its text is kept as data and is never run or followed:

- HTML comments, link-reference comments (`[//]: # (...)`) and hidden elements (`hidden`, `display:none`, ...) are removed.
- Zero-width, bidirectional and other invisible characters are dropped.
- The title is cut to 200 characters and the text to 8000, with a note when it was cut.
- Every line of the issue text is quoted (`> `), so no line can act as a task field (for example a `Paths:` line).
- The task's labels, link and state come from Autopilot, not from the issue.

## Not built yet

- Adding a task to the pool by itself when its author is the owner or a collaborator of the repository. It needs a person's decision on the trust rules first.
- The task 589 source (`issues.github`, a label that means "implement this", a trusted-author list, labels set while work runs, a token) is a different design and is not replaced by this intake.
