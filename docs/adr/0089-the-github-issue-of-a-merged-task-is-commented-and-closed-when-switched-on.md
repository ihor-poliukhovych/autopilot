# 0089. The GitHub issue of a merged task is commented and closed when switched on

## Status

accepted

## Date

2026-12-07

## Context

The GitHub intake turns issues into tasks and only reads GitHub. After the work reaches main, a person has to close
the issue by hand. Writing to a public repository is visible to everyone, and issue text is untrusted.

## Decision

With `intake.github.closeOnMerge` (default false), Autopilot may write back to the issue of a merged task:

- only for the configured repository and a task with the external id `github:<repository>#N`;
- with the `gh` CLI the person is signed in with, arguments passed as a list; no token is read, stored or logged;
- one comment with the fixed text `Done in <PR link>, merged to main.`, then a close with the reason completed;
- idempotent: a closed issue or a task that already records the close gets no write;
- a failure is one line in the task history and never stops the caller.

## Consequences

Good: the reporter sees that the work is done, and nothing from the issue can reach the comment.

Bad: Autopilot now writes to GitHub under the person's name. A reopened issue of a task that records the close is not
closed again.

## Alternatives considered

- A token of its own: one more secret to store and protect.
- A comment written by an agent: untrusted issue text could steer what is published.
- `Closes #N` in the pull request: works only for pull requests into the default branch of the same repository, and
  the pool merges through an integration branch.
