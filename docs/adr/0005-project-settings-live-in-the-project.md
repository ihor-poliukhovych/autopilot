# 0005. Project settings live in the project, out of the agent's reach

## Status

accepted

## Date

Not recorded

## Context

None recorded in DECISIONS.md.

## Decision

Settings are in `.autopilot/autopilot.json` inside the project. The agent cannot
write to `.autopilot/`: the hook denies it and the gate rejects any diff touching it.
Organisation-specific settings stay in the project that uses them.

## Consequences

None recorded in DECISIONS.md.

## Alternatives considered

None recorded in DECISIONS.md.
