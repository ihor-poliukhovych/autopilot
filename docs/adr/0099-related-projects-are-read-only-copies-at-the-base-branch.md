# 0099. Related projects are read-only copies at the base branch

## Status

accepted

## Date

2026-12-08

## Context

Some projects are separate Autopilot projects but depend on each other, for example a backend and the front end that
calls its API. A task in one often needs the contracts of the other (types, routes, shared code). A run sees only its own
worktree: `context` takes project-relative paths and the tool hook denies every path outside the worktree. Triage then
guessed, or parked the task with a vague question.

## Decision

A project may list `related` projects in `autopilot.json`: `{ "project": "<key>", "why": "<one line>" }`. The key must be
another project of the workspace; the config check refuses an unknown key, the project itself, a duplicate and an empty key.

Before a triage or an implementer run, Autopilot prepares a read-only copy of each related project: a detached worktree under
`<workspace>/projects/<this project>/related/<key>`, moved to the head of that project's base branch after its fetch. It is never
the person's working copy. The prompt of the run gets a "Related repositories" section (key, why, folder). The folders go into
the `ReadOnlyFolders` of the tool policy: Read, Grep and Glob work there; Write, Edit and Bash on them stay denied. The reviewer
and the research runs get none.

A triage question may offer an option whose action is `close-and-follow-up` and whose `optionProjects` entry names a related
project. Saving that option closes the task and creates the option's text as a task of that project (not a person task here),
with a line that names the original task. A name that is not in the related list is ignored and the follow-up stays a
person task here. Linking the two tasks with `depends-on` across projects is not part of this decision.

## Consequences

Good: triage and the implementer read the real contracts of a sibling project instead of guessing. The access is bounded:
only listed projects, only read, only the base branch.

Bad: each related project costs a fetch and a worktree per consuming project. A copy that cannot be prepared is skipped with a
warning in the run log, so a run can still go without it.

## Alternatives considered

Reading the person's working copy: refused, it can hold unfinished work and the person may be using it. A shared copy for all
consumers: refused, two projects would race on one worktree. Letting any run read any registered project: refused, access
stays explicit and listed per project.
