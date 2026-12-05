# 0035. Line comments on a diff are mirrored to Azure DevOps and start a rework only after a confirm

## Status

accepted

## Date

2026-12-03

## Context

Task 213 (D-081). A person points at lines of a run's diff and the agent reworks exactly that. Two choices were
open: which pull request host gets the comment as a thread, and whether a comment starts a run at once. The owner
answered both on the task: Azure DevOps only, and a run starts only after a click on a confirm.

Posting a comment to a pull request writes to an outside service on the person's behalf, so the limits of that
write are part of the decision.

## Decision

- Comments are kept locally, in `line-comments.json` of the project's data folder. A comment stores the task, the
  run, the file, the side (`new` or `old`), the line, the text, the author and the time.
- Only Azure DevOps mirrors. When the tracker is Azure DevOps and the run has a pull request, saving a comment posts
  one thread anchored to that file and line, through the project's existing connection. The comment id is the
  idempotency key (a hidden marker in the thread): a retry or a second save never posts a duplicate. The text is
  HTML-encoded in the thread. Another tracker, or a run without a pull request, keeps comments local and says so.
- An edit is not posted again and a delete removes only the local copy: nothing on the outside host is ever
  deleted. A failed post keeps the comment, marks it "Not sent to PR" with the reason, and "Send again" retries it.
  A failed post never blocks a rework.
- Saving a comment never starts a run. "Start rework..." lists every comment not yet sent into a rework and only the
  dialog's "Start rework" button starts one run of the same task on its existing branch and pull request. The
  comments become the instruction, each prefixed with `file:line`, and are locked to that run (read-only, with
  the run number). The server answers 409 when a run of the task is active or a listed comment is already locked.
- Comment text is only ever passed to the agent as the task instruction (a file given to `implement --rework-file`),
  never run as a command, and is shown escaped everywhere.

## Consequences

Good: the review text the person wrote reaches both the pull request and the agent, a stray comment cannot start a
run, and a double confirm cannot start two.

Bad: threads on the pull request do not follow edits or deletes, so they can differ from the local comment. GitHub
needs its own mirror later. A person should check that posting comment text to the pull request is acceptable for
their organisation.

## Alternatives considered

Mirror to GitHub too: rejected for now, Azure DevOps is the only host with existing write-back code.

Start the rework as soon as a comment is saved: rejected, one stray comment would start a paid run.

Follow edits and deletes on the pull request: rejected, it would delete or rewrite text on an outside host that
other people may already have answered.
