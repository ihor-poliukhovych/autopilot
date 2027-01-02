# 0348. The usage-limit resume keeps its claim while the script lives and says when a start led to no run

## Status

accepted

## Date

2027-01-02

## Context

ADR 0344 lets the usage-limit resume start the pool by its start script and leave the pause and the job to the script's own run. The review of
that change left four small gaps.

1. The claim of a launch counted for 10 minutes. When the script was still preparing at the next run of the job, a day later, a second copy
   started beside it.
2. "Resume now" removes the resume job but left its failure file, so the Inbox item and the `doctor` line stayed.
3. The resume passed the usage-limit pause as `replaceable`. It needs none, as it is no person pause. If a person paused the pool between the
   two reads and the script was refused, the reason of their pause was replaced.
4. A script that always ends after more than 3 seconds and before its pool run was tried once a day without a word.

## Decision

This amends ADR 0344 (which is not edited).

1. `PoolScriptStarter.TryStart` takes an optional `claimedFor`. The resume passes 3 days, so a live process keeps the claim until the next
   run of the job. The update, the auto-start and the watchdog keep 10 minutes. A claim whose process has ended holds nobody.
2. `PoolOperations.ResumeAsync` clears the failure file of the resume job (`ScheduleFailureMarkers.ResumeJob`).
3. `LimitResumeStart` no longer passes `replaceable`. A refused script replaces a usage-limit pause and leaves a person pause as it is.
4. After a launch the resume stores the creation time of the pause it launched for (`pool.limitResumeLaunch.<project>`). When the job finds the
   same pause again, it writes the failure file of the resume job saying that the last start by the script led to no pool run, so the Inbox
   shows it, and starts the script again.

## Consequences

Good: no second copy of a slow script; a person's pause keeps its reason; the Inbox names a start that never led to a run.

Bad: a process id reused by another process within 3 days holds the claim until that process ends; the next run of the job after that tries again.

## Alternatives considered

- Check that the pid still belongs to the script: rejected, the launcher gives no stable identity to compare.
- Pause the pool after a start that led to no run: rejected, a message to the Inbox is enough and the next run tries again.
