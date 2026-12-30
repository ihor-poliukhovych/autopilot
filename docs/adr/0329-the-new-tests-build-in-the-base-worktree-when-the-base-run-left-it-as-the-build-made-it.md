# 0329. The new tests build in the base worktree when the base run left it as the build made it

## Status

accepted

## Date

2026-12-30

## Context

A gate builds up to three worktrees from nothing. `gate-basetests` (the new tests on the old code) made its own worktree at the base
commit and ran the full configured build, although `gate-base` had just built the same commit and thrown its worktree away. Since
28 December that was 82 builds, 52 of 376 gate minutes. A clean build took 77 s, a build after one added test file 26 s.
[ADR 0296](0296-the-old-code-is-built-only-for-the-test-projects-that-run.md) keeps the `gate-basetests` build as configured; that stays.

Reusing the folder is safe only if it gives the answer a new worktree gives. `git reset --hard` and `git clean -ffd` put back tracked and
untracked files but leave **ignored** files alone. What the base test run wrote into `bin` or `obj` (a file a test creates with
`FileMode.CreateNew`, a changed copy of a fixture) stays for the build and the run of the new tests, and an ignored source file under a
project folder is compiled. A new test could fail on the base only because of such a file, and the gate takes that as proof.
A build can also fail only because it runs a second time in one folder.

## Decision

- When this gate ran `gate-base` itself and built it as configured, the worktree is kept until `gate-basetests` ends, and is always
  removed then (also after a timeout or a stop, also when the stop comes during the comparison below). A base built project by project
  (ADR 0296) is not kept. The cached base, the base of another task, a base run of only the failing tests and a missing worktree keep
  today's path: a new worktree.
- After the configured build and before the tests of the base run, the gate records every ignored file (`git ls-files --others --ignored
  --exclude-standard`): path, size and SHA-256 of the content (a link: its target). The record lists files only: **empty folders are not
  seen by the record**, so an empty folder that the base test run made or removed does not lead to a new worktree.
- Before the reuse, the worktree is reset to the base commit (`git reset --hard`, `git clean -ffd`), `git status --porcelain` must be
  empty, and the ignored files are recorded again. When any file was added, changed or removed, or the record cannot be made, the kept
  worktree is removed and a new one is made. The log says so: `== gate-basetests: a new worktree is made, because the base test run changed
  the ignored files (n): added bin/out.db, ...`. Setup and the configured build then run in the reused or the new folder as before; only the
  configured build is used, also with `gate.baseBuildsOnlyTestProjects`.
- When the configured build fails in the reused worktree, the kept worktree is dropped, and setup, build and the test run are repeated in a
  new `gate-basetests` worktree. Only that second result counts: a build that fails only in the reused folder gives `PassesOnBase` or
  `FailsOnBase` from the new worktree, and one that fails in both gives `DoesNotBuildOnBase`. A build that cannot run twice in one folder
  never becomes `DoesNotBuildOnBase`, which the gate accepts as proof.
- A record of more than 100,000 ignored files or 2 GiB is not made: a new worktree is made then, because the record would cost about what
  the reuse saves. The reuse never gives another answer than a new worktree; when that is not certain, the new worktree is made.

## Consequences

Good: in the ordinary case (a fresh base run whose tests leave the ignored files as the build made them) one base worktree is made and
`gate-basetests` builds incrementally, about 25 s per gate. The answers "fails on base", "passes on base" and "does not build on base"
are the same as before.

Bad:

- The record hashes the ignored files twice (after the build and before the reuse); with large ignored folders (for example `node_modules`)
  that costs seconds, and over the caps the gain is given up. A full hash of all ignored files of this solution takes about half a second.
- A test run that writes any ignored file (a log, a database, `TestResults` inside the project) costs the reuse; the gate is then as slow as
  before, never wrong.
- A build that fails in the reused folder costs the time of the new worktree on top of the failed build.
- The base worktree stays on disk a little longer.
- An incremental build is trusted to compile what a clean build compiles; only ignored files and files git sees are controlled by the gate.

## Alternatives considered

- Reset and clean only (no record): ignored files of the test run would reach the build, as described above.
- `git clean -ffdx`: it would also delete the build output, so nothing would be saved.
- Reuse only when the test command writes nothing: no tool knows what a test writes.
- Judge a failed build in the reused folder as it is: a build that cannot run twice in one folder would become `DoesNotBuildOnBase`.
