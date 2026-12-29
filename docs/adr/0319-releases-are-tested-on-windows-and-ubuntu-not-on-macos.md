# 0319. Releases are tested on Windows and Ubuntu, not on macOS

## Status

accepted

## Date

2026-12-29

## Context

The daily release needed green tests on Windows, Ubuntu and macOS (ADR 0266). GitHub often gives the macOS job no machine:
the job ends as cancelled after about 15 minutes, and nothing is published although nothing is wrong. ADR 0294 (publish
after two such days) and ADR 0318 (start the job again) worked around this only for scheduled runs, with much code.

## Decision

The macOS job is removed from `release.yml`. The full test suite runs on Windows and Ubuntu, and a version is published
when both are green. The gate of ADR 0294 and the restart workflow of ADR 0318 are removed. This changes ADR 0266 only in
the list of systems. The README says that releases are not tested on macOS.

## Consequences

Good: a missing macOS machine no longer blocks a release, and no job has `actions: write` any more.

Bad: a fault that shows only on macOS reaches users untested. Ubuntu covers most of the shared Unix code, but not the
Terminal sign-in, launchd, or a temp folder that is a link.

## Alternatives considered

- Keep the job and ignore its result: each run still waits for a machine, and nobody reads a red job that changes nothing.
- Keep ADR 0294 and ADR 0318: a run by hand still fails without a machine, and so does the first day.
- An own macOS machine: there is none.
