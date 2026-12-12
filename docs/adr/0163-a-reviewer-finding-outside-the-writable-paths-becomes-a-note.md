# 0163. A reviewer finding outside the writable paths becomes a note

## Status

accepted

## Date

2026-12-13

## Context

In an A/B eval of the prompts (3 runs of 10 cases), the reviewer asked for a change to a README that is outside the
writable paths. The fix round cannot write there, so the finding could never be fixed: it only used up the review rounds
and rejected a run that was otherwise correct. The reviewer and triage prompts did not say where the implementer may write.

## Decision

- The reviewer prompt and the triage prompt list the writable paths. The reviewer is told that a change needed outside the
  writable paths and the task's paths is a `note` for a person, and triage is told not to put such a path in `writePaths`
  or in the acceptance criteria.
- As a backstop, `OutOfScopeFindings.Apply` runs on every parsed review (in `ReviewAsync`). A finding whose file is outside
  the writable paths and the task's paths becomes a note, with the prefix "Outside the writable paths, for a person". A
  finding that is about security, or whose file is on a protected path, stays a finding. When no finding is left the
  verdict is approve. A finding that names no file is never moved.
- The triage prompt no longer asks to run tests (triage has no shell), the ADR numbering rule reads the same in triage
  and in the knowledge base section, and the fix-step rules tell the implementer to name a reserved record in `doubts`
  instead of asking a question.

## Consequences

Good: a run is not rejected for a finding nobody can fix; the finding is kept in the review output for a person. In the
eval the two README cases went from 2/3 to 3/3 and output tokens fell about 11% with no loss on the trap cases.

Bad: security is recognised by a word list, so a security finding worded without those words, on a file outside the
writable paths, becomes a note. Protected paths are the guard for the files that matter most.

## Alternatives considered

- Only change the prompt. The reviewer still sometimes raises such a finding, and a prompt cannot be relied on to stop it.
- Widen the writable paths to docs. That gives the implementer more write access than the project chose.
