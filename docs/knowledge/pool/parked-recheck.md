---
title: What the pool does with parked tasks in Autopilot mode
kind: feature
tags: [pool, pool-master, autopilot-mode, parked, ui]
status: current
updated: 2026-12-01
sources: [321, 335, 577, 583]
roles: [triage, implementer, reviewer]
---
# Parked tasks in Autopilot mode

`PoolParkedRecheck` runs after a park, after a merge and at each self-check (D-067). It only acts in Autopilot mode.

| Park | What happens |
|---|---|
| waits for a task that merged | back to the pool |
| infrastructure error | back once, after the pause |
| retries used up, a file cannot be written | the reason names the file; one attempt once it can be written |
| retries used up, otherwise | master review; one attempt when `ParkReviewGuard` agrees, else "Stays for you: ..." |
| already done | the proof is checked; a person closes it or says what is missing |
| everything else | stays |

- The words are in `ParkTexts`. A new reason is put ahead of the old one after ` | Before: `; read the old one
  with `ParkTexts.Original`, so texts do not stack and the park keeps its kind.
- What the re-check remembers is `PoolStateStore.ParkReview`. `Unpark` means "a person puts it back" and forgets it.
  The pool itself uses `RemoveParked`, which keeps it. Do not call `Unpark` from automatic code: the task would
  get a new extra attempt each time, in a loop.
- Undo of a put-back is in `SelfAnsweredAudit.Undo`. It needs the record that `SetPutBackUndo` stores.
- `ParkEvidenceCollector` depends on the text of run folders: `REJECTED.md` ("output in slice-N-test.txt",
  `[tests.pass]`, "## Reviewer findings"), the rerun line "running them once more alone:", the flaky line,
  `base.txt`, `gate.json`, and the deny reasons in `hook-log.jsonl`. A change to one of these needs a change here;
  without it the collector finds nothing and the task stays with a person.
