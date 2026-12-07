# 0072. Gate presets and label-only per-task limits

## Status

accepted

## Date

2026-12-07

## Context

The two size limits of the merge gate (`gate.maxFilesChanged`, `gate.maxSourceLinesChanged`) were one pair of numbers
per project. Some tasks need more room, and a project should be able to change its size class with one setting. A
limit the working agent can raise is no limit.

## Decision

- `gate.preset` names a set of the two limits in `gate.presets` (`small`, `normal`, `large`; `normal` equals the
  defaults). There is no test-line limit (D-034).
- A task overrides a limit only with the label `gate:files=N` or `gate:source=N`. Task text is never read.
- `GateLimitResolver` is the one place that computes limits: task label, then explicit project value, then preset,
  then built-in default. It records the source of each limit.
- A project value counts only when it differs from what applies without it. Other values are dropped on load and are
  not written, so the setup wizard writes only `gate.preset`.
- A label limit is not multiplied by the slice count.

## Consequences

Good: one switch changes a project's limits; every consumer shows the same number and says where it came from; the
agent cannot raise its own limit.

Bad: a hand-written value equal to the preset is lost on the next save. An older file that has explicit numbers which
differ from a newly chosen preset keeps them until a person removes them. Whoever may label a task (also a tracker
import) may raise its limit.

## Alternatives considered

- A `Gate:` line in the task text: the text is edited by many paths, including agents.
- A test-line limit: removed by D-034, not brought back.
- Keeping explicit numbers next to the preset: then changing the preset would change nothing.
