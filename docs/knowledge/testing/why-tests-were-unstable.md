---
title: Why tests were unstable under load
kind: feature
tags: [testing, flaky-tests, parallel, timeouts]
status: current
updated: 2026-12-01
sources: [568, 524, 714, 717, 695]
roles: [triage, implementer, reviewer]
---
# Why tests were unstable under load

From 29 Nov 2026, with several agents running, full test runs failed on good branches, usually in a few different
tests each time. D-029 and D-061 run failed tests once more, which hides this but does not remove it. The decision
is D-064 and the rules are in `docs/TESTING.md`.

## Causes that were reproduced

- **A fake `dotnet` copied an old test report.** `copy` keeps the source file's time stamp. The gate counts only
  reports written after the test command started, with two seconds of slack, and the checked-out report was older
  than that as soon as the build took longer. With a build slowed to a few seconds the counts were unknown on every
  run. The fake now writes the report with `type`.
- **Reading the update log broke the update (a product defect).** `UpdateService.ReadProgress` used
  `File.ReadAllLines`, whose sharing mode does not allow another writer. The page reads the progress while the
  update appends to the log; an append at that moment throws, and the update ends as failed. A unit test showed the
  conflict: the log could not be read while it was open for appending. The reader now shares the file for writing.
  That this is what made `UpdateApiTests` fail is likely, not shown; those tests also gave the update only 100
  looks of 50 ms.
- **A test cut the repository path at the word `tests`.** `TaskTreeApiTests` failed in every clone whose own path
  contains it. Not a load problem.

## Causes found in the code

- **Time budgets and sleeps as sync points:** wait loops with a fixed number of turns in several classes, "hold for
  at most 20 seconds, then 300 ms more", elapsed-time limits on a page load, a regex run and a stream read. On a busy
  computer the budget ends before the work does.
- **Two wall-clock limits on the secret redactor's long-input test:** the test's own ten seconds, and the product's
  two-second regex match timeout, which turns the result into "unprocessable". At 150,000 repeats the slowest case
  took 1.1 s on a computer with 16 logical processors, so removing only the test's limit would not have been enough.
  At 30,000 repeats it takes about 0.3 s.
- **Shared process state:** PATH was changed while other tests of the same host ran. A lock only kept the users of
  the fake apart from each other, and waiting for it blocked a test thread.
- **Open SQLite files:** some shared fixtures deleted their folder with pooled connections still open.
- **No limit on parallel tests:** each host ran as many tests at once as the computer has logical processors, next
  to other hosts and agents.

- **A fake runner told tasks apart by a substring of the prompt (task 695).** The test chose its task marker with
  `request.Prompt.Contains("ONE")`. A prompt carries project context, which depends on what already merged, so
  task TWO's prompt could contain "ONE" when task ONE merged first. TWO then wrote `src/ONE/Work.cs`, the same
  file and content as ONE: an empty change, "the implementer made no changes", the task parked. The pool run still
  exits 0 (a parked task is not an error), so the only symptom was "Done 1" instead of "Done 2". The order of the
  merges is a race, hence a pass on re-run. The marker now comes from the task's own `Paths: src/ONE/**` line.

## What it costs

The limit of eight threads and the tests that now run alone make the CLI test project, the slowest one, slower: 12 and
14.5 minutes in two runs, against 9 in one run of the unchanged code. With a limit of four it took 23 minutes, close
to the gate's limit of 30. All were measured on 30 Nov and 1 Dec on a computer that also did other work, and times
varied a lot with that work (the Core tests took between 3 and 11 minutes), so these numbers are rough.

## Not shown

- That the 3 Dec 2026 failures of `PoolUnattendedCliTests.Two_untriaged_tasks_run_together_and_each_triage_counts_as_one_agent_run`
  ("Done 2" missing) had the cause below. It is the likely one, not reproduced on the CI machine (task 695).
- That the suite is stable under load: the check of five green runs next to three other copies of the suite is a
  person's check after the merge.
- That the shorter redactor input still catches every kind of bad backtracking.
