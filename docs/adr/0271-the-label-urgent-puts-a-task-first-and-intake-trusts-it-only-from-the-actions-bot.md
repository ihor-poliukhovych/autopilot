# 0271. The label urgent puts a task first, and intake trusts it only from the Actions bot

## Status

accepted

## Date

2026-12-25

## Context

Issue 937. Since the daily test run (ADR 0266) a red night opens one issue with the labels `bug`, `tests-red` and `urgent`. Nothing
read `urgent`: the issue was imported and queued at the end of the pool, so with 25 waiting tasks the fix started a day later and no
version was published meanwhile. ADR 0012 says that issue text and labels from outside are untrusted. A label that moves a task to
the front of the queue must not be one that any stranger can add to an issue.

## Decision

- **The pool puts urgent tasks first.** A task with the label `urgent` that enters the pool (`pool add`, the intake, an answer that
  puts it back) is placed at the front of the waiting tasks, behind the urgent tasks that are already at the front. When `urgent` is
  added to a task that already waits (`task label`, the site, or an intake sync), the task moves there once. Removing the label moves
  nothing. A person can move the task with `pool move`; the pool never moves it again because of the label unless the label is added
  again. Running tasks are not stopped, started tasks still run first (ADR 0075), and `depends-on` still holds.
- **Intake copies `urgent` from one author only.** The GitHub intake copies `urgent` only from an issue whose author is the GitHub
  Actions bot account (the author's login is `github-actions[bot]`, `app/github-actions` or `github-actions`, and GitHub says the
  account is a bot). A name in the title or the text does not count. For every other issue `urgent` is dropped, as every label
  except `bug` and `idea` was before. The check also applies when a sync finds `urgent` added later to an issue that is already
  imported.
- **A person sets it locally.** `autopilot task label <id> urgent` or the site sets `urgent` on any task, and that moves a waiting
  task too.

## Consequences

- The issue that `release.yml` opens becomes an urgent task and its fix starts next.
- Only the Actions bot of the repository that intake reads can open such an issue with the workflow token, so a stranger cannot jump
  the queue by labelling an issue.
- A person who removes `urgent` from a bot task and later meets a sync that still sees the label on the issue gets the label back
  and the task moves again.
- A new urgent task can overtake a task a person moved to the front by hand when it is not among the urgent tasks at the front.

## Alternatives considered

- Copy `urgent` from every issue: any person who may label an issue, or whose issue is labelled by an automation, could move the task
  to the front. Rejected by ADR 0012.
- Trust the bot by a name in the issue text or a marker line: the text is untrusted data. Rejected.
- A separate priority field instead of a label: the label already travels with the task and shows in every list, and the issue
  asks for a label.
