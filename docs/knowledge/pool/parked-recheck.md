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

- Park codes (task 744): `pool_parked.code` (migration 025) holds a `ParkCode`; `ParkCodes.Of(code)` is the one
  property table (`Recheck` cause or null, page group and wait code, needs a person). Every park site (`PoolRunner`,
  `PoolParkedRecheck`, `SelfAnsweredAudit`) writes a code; the re-check (`PoolParkedRecheck.Classify`) and the page
  (`PoolWaiting`) read the code and the table, not the reason. The text is for display only. Two words stay words:
  the `MasterGuard.SafetyNet` check, and the category (owner-only categories turn "parked" into "owner-only").
- Codes that carry a message (`NotMadeReady`, `Interrupted`, `SetupRefused`) are chosen by `ParkCodes.ForText` when the
  park is written, so the re-check gives what the words gave before codes. `BlockedFiles` and `StaysForYou` are what the
  re-check writes for a used-up task; both are put back like `RetriesUsedUp`. `PutBackUndo.Code` keeps the code for Undo.
- Stale triage (task 907): when the implementer step refuses because the text of the task changed since its triage
  (`StaleTriageText`), `PoolRunner.RetriageStaleAsync` triages the task again at once, with no person. Each retriage
  takes one agent run of the daily budget (kind `stale-retriage`) and at most `triage.autoRetriageMax` happen in 24
  hours per project. Agent-ready: the task runs on. Needs-human: it is parked as the question (`NotReady`). Cap reached or
  no triage result: parked as `StaleTriage` (a person triages by hand). Budget used up: the task stays queued.
- Migration 025 sets the code of existing rows from today's words, in the order of `ParkCodes.Infer`; a test runs both
  on one reason per marker. A row with no code at all (a direct caller of the store) is read once through `ParkCodes.CodeOf`.
- Behaviour kept as it was, not decided here: `MergeUndone`, `HelperFailed`, `Defect` and the task 747 contradiction
  (follow-up task). `SafetyNet` stays text-based.
- An undone merge has three codes with the same page group (`GateFinding`): `MergeUndone` (never put back),
  `MergeUndoneInfrastructure` (an infrastructure word in the text, as before: back once) and `MergeUndoneNotReady`
  (a not-ready word: back), so the re-check result is what the text markers gave.
- Other pairs that keep the old results: `RetriesUsedUpStays`, `BlockedFilesStays` and `NotReadyStays` keep the page group
  of their kind but are never put back (a stay word in the text); `Waiting` (only waiting or dependency words) is put back
  like `NotReady` but shows as parked, not as a question; `AlreadyDoneLegacy` (an older build's text) is checked like
  `AlreadyDone` but shows as a question. `ParkCodeLegacyTests` keeps a copy of the old text classifiers and checks that
  the codes give the same re-check result and wait code.
- A failed research run writes a `ResearchFailed` row, so it shows in the Inbox.
- A new code is one enum value, one row in `ParkCodes` and, if the page text differs, one case in `PoolWaiting.DisplayOf`;
  the tests over `Enum.GetValues<ParkCode>()` check that the table and the page agree.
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
