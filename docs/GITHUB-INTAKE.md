# GitHub issue intake

Bugs and ideas sent through the app's "Report a bug or share an idea" end up as GitHub issues.
The intake turns the open ones into tasks in the project's Inbox, so nobody has to copy them by hand.
It is a safe import only: it reads GitHub, it never writes to it, and nothing it imports joins the pool by itself.

## Setting

`intake.github` in `autopilot.json` (also the "GitHub issues" block of Settings, section "Tasks and tracker"):

| Key | Default | Meaning |
| --- | --- | --- |
| `enabled` | `false` | Off until you switch it on. |
| `repository` | none | `owner/name`. Required when the intake is on. |
| `labels` | `["bug", "enhancement"]` | An issue with any of these labels is taken in. |
| `intervalMinutes` | `30` | How often the pool loop looks (5 to 1440). The Settings page offers 15, 30 and 60. |
| `closeOnMerge` | `false` | Comment on and close the GitHub issue when its task reaches main. Saved only: it has no effect yet. |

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

## Issue text is untrusted

Anyone can write an issue. Its text is kept as data and is never run or followed:

- HTML comments, link-reference comments (`[//]: # (...)`) and hidden elements (`hidden`, `display:none`, ...) are removed.
- Zero-width, bidirectional and other invisible characters are dropped.
- The title is cut to 200 characters and the text to 8000, with a note when it was cut.
- Every line of the issue text is quoted (`> `), so no line can act as a task field (for example a `Paths:` line).
- The task's labels, link and state come from Autopilot, not from the issue.

## Not built yet

- Adding a task to the pool by itself when its author is the owner or a collaborator of the repository. It needs a person's decision on the trust rules first.
- Commenting on the issue and closing it when the task reaches main. It writes to GitHub, so it needs a person's review first.
- The task 589 source (`issues.github`, a label that means "implement this", a trusted-author list, labels set while work runs, a token) is a different design and is not replaced by this intake.
