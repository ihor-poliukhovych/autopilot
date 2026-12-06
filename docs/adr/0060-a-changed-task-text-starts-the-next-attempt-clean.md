# 0060. A changed task text starts the next attempt clean from the base

## Status

accepted

## Date

2026-12-06

## Context

With `Pool.Retry.Continue` the next attempt continues the last kept branch `autopilot/<id>-attempt-N`. Task 685 (a
docs-only audit) wrote loader code by mistake in attempts 1 and 2. The gate rejected it and the pool master rewrote
the task narrower, but the next attempts still continued the old branch with the wrong code. It kept conflicting with
the integration branch and failing unrelated tests, and the task looped for 7 attempts. A kept attempt answers the
text it was made for; when the text changes, that work can hold exactly what the new text rules out.

## Decision

The pipeline records the hash of the task text in the run folder (`attempt-text.txt`) each time an attempt starts.
When the next attempt sees a kept attempt branch, a different hash, and is not a delta attempt (ADR 0056), it does not
continue: it creates the worktree from the base branch, logs that the text changed since attempt N, and leaves the
kept branch untouched. A delta attempt still continues the kept branch (the gated head is on it). The same text, or
no recorded hash (runs from before this record), behaves as before.

## Consequences

Good: a rewritten task no longer inherits code the earlier text produced; the kept branch still holds the old work.

Bad: a small edit that triage does not tie to the gated text (`SameScopeAs`) loses the earlier work on the new branch,
and the attempt does the whole task again.

## Alternatives considered

Compare only the checkpoint hash: a rejected attempt deletes the checkpoint, so the hash would be unknown exactly in
the loop case. Delete the kept branch on a text change: the earlier work is worth keeping for the owner to read.
