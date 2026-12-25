# 0268. A person's comments after the last implementer run are binding in the implementer and reviewer prompts

## Status

accepted

## Date

2026-12-25

## Context

Issue 943. A person read the held change of a parked task, wrote a task comment that said what to change, and put the task back
in the pool. The next implementer run and review never saw the comment, the change came out the same and the gate held it again.
Local comments were read for triage and some pool decisions, but no prompt of the implementer or the reviewer contained them.

## Decision

When a run of a local task starts, the comments written on it after its last implementer run (the last stored `builder` step)
are read once. Comments of the person (the default author) and of the pool master are included. Comments of Autopilot itself
(`autopilot`, `research`, ...) and comments marked as synced with a tracker are left out.

- The implementer prompt and the reviewer prompts (full and delta) get the section "A person sent this back", oldest first,
  newest last. In the implementer prompt it stands above the findings of earlier reviews.
- The points are binding. The implementer says how it did each one. The reviewer says for each point whether it is done; a point
  that is not done is a blocking finding.
- The comments of a tracker item stay untrusted prompt data (ADR 0123, ADR 0215): a task whose source is a tracker never gets
  this section.
- `pool unpark` takes `--note`, stored as a comment the way `ParkedEndings.RetryWithNote` stores it. `pool unpark` and the Inbox
  action, now named "Send back with a note", say that the comments will be given to the agent.

## Consequences

- A comment written before the last implementer run is not given again.
- Anyone who can comment on a local task can steer the agent; this is the same trust as editing the task text.
- The run reads the comments once at its start; a comment written during a run is given to the next one.

## Alternatives considered

- Put the comments into the task body: rewrites the text hash and restarts triage (ADR 0060).
- Include tracker comments too: rejected, they are untrusted text.
