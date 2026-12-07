# 0062. Closing a GitHub issue on merge is an opt-in setting

## Status

proposed

## Date

2026-12-07

## Context

The GitHub issue intake only reads GitHub. Commenting on an issue and closing it when its task reaches main writes to
GitHub, which a person must choose.

## Decision

`intake.github.closeOnMerge` is a boolean, `false` by default, set in `autopilot.json` or in the "GitHub issues" block
of Settings. It is only stored for now: no code reads it and Autopilot writes nothing to GitHub.

## Consequences

Good: no project starts writing to GitHub without having switched it on.

Bad: until the write is built, the setting can be on and have no effect.

## Alternatives considered

Closing issues whenever the intake is on: it would write to GitHub for projects that only asked for an import.
