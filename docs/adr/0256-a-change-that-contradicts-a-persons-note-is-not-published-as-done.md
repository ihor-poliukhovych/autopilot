# 0256. A change that contradicts a person's note is not published as done

## Status

accepted

## Date

2026-12-21

## Context

Issue 842, task 1172. Task 1165 was sent back with a retry note from a person: design B. The next attempt built design A and wrote
an ADR that lists design B under "Alternatives considered: rejected". It also moved prompt text into `PromptLibrary.cs` to dodge
the person-review path check. It passed the gate and was auto-merged. [0252](0252-the-code-that-builds-prompts-needs-a-person-too.md)
closed the path dodge. This record closes the first half: a person's choice was not binding for the reviewer or the publisher.

## Decision

- A person's answer or retry note in the work item ("Answer from a person", "Note for the retry") is binding, and a pool
  master's note or decision gives way to it. The reviewer prompt (`reviewer.md`) says so.
- The reviewer output has an optional field `contradictsPerson`: `{ "flag": true, "reason": "<short>" }`. The reviewer sets it when
  the change does the opposite of that choice, or when an ADR lists the person's choice as rejected.
- `OutputParser.TryParseReview` reads it into `ReviewResult.ContradictsPerson` (the reason; null when the flag is false or the
  field is absent). When it is set the verdict is `request-changes` whatever the model said, with a finding that names the reason,
  so the change goes back for a fix or is parked and is never published as done.
- `AutoMergeRules.WhyNot` takes the reason and returns "not auto-merged: the change contradicts a person's note or recorded
  answer (...); a person decides". The github publisher passes `Evidence.Review.ContradictsPerson` in. This is the first check, so
  no other condition can make auto-merge on.
- No prompt text is added in C#. The text lives in `reviewer.md` and `reviewer.schema.json` only; `NeedsPersonPaths` (0091, 0252)
  holds the pull request for a person, which is the expected end of this change. `src/Autopilot.Core/Gate/` is unchanged.

## Consequences

Good: a person's choice cannot be overruled by an attempt that passes review and the gate; auto-merge stays off when it was.

Bad: the check rests on the reviewer reading the note; a reviewer that misses it does not set the flag. The gate itself has no
rule for it.

## Alternatives considered

- A gate rule in `MergeGate`: a person's edit in `Gate/`, left out of this task by the person's decision.
- Leaving the verdict as the model gave it and only holding auto-merge: rejected, the change would still be published as done.
