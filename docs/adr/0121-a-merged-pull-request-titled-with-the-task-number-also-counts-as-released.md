# 0121. A merged pull request titled with the task number also counts as released

## Status

proposed

## Date

2026-12-08

## Context

ADR 0110, section 4, says a task is released when the tip of its branch is an ancestor of `origin/<base>`, the gate
passed, and the task is not parked, queued or running. That finds only work that went through the pool's own merge. A task
whose pull request was squash-merged into the base some other way (a person, another agent session, a pull request opened
by hand with the title `#<task number> ...`) has no branch tip in the base, so `task close-merged` and the released check
never close it (issue 355). In one project 25 open tasks had merged pull requests; the pool kept some of them queued and
picked up work that was already done.

## Decision

Extend the rule of ADR 0110, section 4, with a second proof. A task also counts as released when the project's GitHub
remote has a merged pull request into the configured base branch whose title starts with `#<task number> ` (the number,
then one space: `#12 ` is task 12, never task 1 or 123), and the task has no open pull request whose title starts the
same way. A closed pull request that was not merged is no proof.

- The evidence is the pull request address. It goes into the `released` event as the new optional field
  `mergedPullRequest` (the existing fields, including `pullRequest` for the final pool pull request, keep their meaning;
  `commit` is the merge commit when GitHub reports it, otherwise left out), into the history line "Released in <base> by
  the merged pull request <url>", and into the comment on the GitHub issue when `closeOnMerge` is on. `task close-merged
  --dry-run` prints the pull request it found for each task.
- The exclusions are the same as before and are applied first: a parked, queued or running task is never looked up.
  The gate verdict is not asked for here, because the work did not go through the gate.
- One `gh pr list --state all --base <base>` call lists the recent pull requests of the whole project; the match is done in
  memory, never one call per task. The released check makes the call only when it also fetches (at most about every five
  minutes, or forced after a merge) and only when some task is still open after the git rule, so it is as rare as the fetch.
  `task close-merged` and the Tasks page button make the call each time a person asks.
- A project whose base remote is not on GitHub has no such source and keeps the git rule only. When `gh` is missing, not
  signed in, the network fails or the answer cannot be read, the check falls back to the git rule alone and prints one
  line, "Pull request lookup skipped, using the git rule only: <reason>."; it never fails the tick.

## More ways to find the merge (issue 502)

Pull request titles often carry no task number (`[autopilot] {title}`, or a plain title), so merges made outside the
pool were not found. A title that starts with `#<task number> ` still wins and behaves as above. When none does, a pull
request into the base also counts when its title does not start with another number and one of these holds:

- its head branch is the task's branch (`branchTemplate` or `branchPrefix` with the id, `autopilot/<id>`, or the branch
  of the last run);
- its title, trimmed, equals the task title, plain or rendered with `prTitleTemplate` or the commit style;
- only for a task a person closed or is closing: its head branch has the id as a whole path segment (`task/80`,
  `task/80-slug`; a slug starts with a letter, so `release/8-1-0` is not task 8).

The last rule never closes an open task, because branches are often named after issue numbers. A head branch in a fork
is not read. A pull request merged before the task was created does not count. An open pull request that matches blocks,
as before. More than one merged pull request that fits, or one title shared by more than one task, records nothing and
prints why. It stays one list call (now with `headRefName`, `mergedAt` and `isCrossRepository`).

The released check also looks up, once each, the closed tasks with no recorded merge (not split, duplicate, group,
queued or running ones), and writes only the `released` history line and event for those it finds. The numbers it did
not find are kept in `released-closed-checked.txt` in the project folder. That event acts like any other release: a
project with tracker write-back gets the final comment (ADR 0138) for such a task, also for one closed long ago.

On the card, a finished item with no known merge now has every step skipped, Done included. This replaces lighting the
steps its history shows (ADR 0148) and the lit Start and Done of ADR 0078, point 4; the status texts stay, except that
a local or `Closed` item Autopilot never worked on says `Closed`.

## Consequences

Good: a task whose work reached the base by any route is closed with proof a person can open; the queue and the open
list stop showing finished work; the git rule and the `released` event stay as they were for existing readers.

Bad: the rule trusts a title convention, so a pull request typed with the wrong number would close the wrong task (the
close can be undone with `task reopen`, and the pull request address is in the history); the listing reads only the most
recent 300 pull requests, so an older merge is not seen; one more `gh` call per fetch.

## Alternatives considered

- Match `Closes #N` in the pull request body, or a squash commit subject on the base. Not done now: the title is the
  convention the pool and people already use, and the commit subject needs a log walk. Both can be added to the same
  listing later.
- Look up each task's pull requests one by one. Rejected: one call per open task on every tick.
- Ask the pool to skip a queued task whose work is already on the base. Left to a later change; closing the task already
  takes it out of the queue.
