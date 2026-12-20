---
title: Second-opinion reviewer
kind: feature
tags: [pipeline, review, model, risk]
status: current
updated: 2026-12-02
sources: [218]
roles: [implementer, reviewer]
---
# Second-opinion reviewer

An optional, advisory read of the finished change by a second reviewer on a different model (ADR 0014).

## Settings (`.autopilot/autopilot.json`)

```json
"secondOpinion": { "enabled": true, "minRisk": "high", "model": "<a model other than the reviewer's>" }
```

- Off by default. `minRisk` is the lowest triage risk that gets one (`low`, `medium`, `high`; default `high`).
- `model` is required when `enabled` is true and is checked against the known models. It must differ from
  `roles.reviewer.model` and from the project `model`, or the config check reports it.

## What it does

- Runs once, at the end of the Review step (`ReviewStep`, after the reviewer's last round), through
  `RunSecondOpinionAsync`. The agent runs with the Reviewer role's policy plumbing but its own model, prompt
  (`Prompts/second-opinion.md`), schema and tools: Read, Grep, Glob only, no writable paths.
- It sees the work item and the diff, not the first review, so the read stays independent.
- Findings need a file and a line (`OutputParser.TryParseSecondOpinion` drops the rest); at most 5.
- It also answers three questions in one or two sentences each: is the change a meaningful win, what is the risk of
  merging it now, does it add more complexity than it is worth (`meaningfulWin`, `mergeRisk`, `complexity`). They are
  listed in the section below, with or without findings; a missing or blank answer reads "not answered".
- Written to `second-opinion.json` in the run folder, to `Evidence.SecondOpinion`, and to the section "Second
  opinion (advice only)" of `PULL_REQUEST.md`, which the run page shows. The step is recorded as role
  `second-opinion` in the run log ("Second opinion" in the Review stage).
- It never changes the verdict: the gate, the fix rounds and the merge decision do not read it. A failed run or an
  answer that is not JSON is logged and skipped.

## Limits

- A run resumed after its review had finished does not run it.
- A gate rejection writes `REJECTED.md`, which does not carry the second opinion; `second-opinion.json` is still there.
