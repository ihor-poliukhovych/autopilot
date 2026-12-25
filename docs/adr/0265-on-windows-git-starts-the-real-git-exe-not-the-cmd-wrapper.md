# 0265. On Windows, git starts the real git.exe, not the Git\cmd wrapper

## Status

accepted

## Date

2026-12-25

## Context

Git for Windows puts `Git\cmd` on the PATH. The `git.exe` there is a small wrapper that starts
`Git\mingw64\bin\git.exe`, so every `git` start by name made two processes. Measured under full gate load (issue #907):
about 400 `git.exe` processes in 30 seconds, most of them with the wrapper as parent; `git --version` took 384 and
334 ms through the wrapper and 150 and 129 ms directly. The wrapper also prepares the environment: it puts
`mingw64\bin` and `usr\bin` first on the PATH, which hooks (shell scripts) and credential helpers rely on.

## Decision

`GitExecutable` (`src/Autopilot.Core/Process`) resolves the real git once per process. On Windows, when the first
`git.exe` on the PATH sits in a folder `Git\cmd` and `..\mingw64\bin\git.exe` exists, a start whose program name is
`git` uses that file, and the child's PATH begins with that install's `mingw64\bin` and `usr\bin`, ahead of the PATH it
had. `ProcessRunner.RunAsync` applies it to every start, so all `RunAsync("git", ...)` calls and the product's direct
`ProcessStartInfo("git")` starts (StallTracker, FolderIndex, KbCommand) use it. When the real file is not found, and on
Linux and macOS, `git` is started from the PATH as before. Callers and test fakes still say `git`; only the start
changes, so fakes that match the program name keep working.

## Consequences

Good: one process per git call instead of two on Windows, in the product and in the tests that use `ProcessRunner`.
A hook runs with the same PATH as before (a test commits in a real repository with a pre-commit hook).

Bad: a Git for Windows install with another layout keeps the old behaviour. The cached path is not refreshed when git
is reinstalled while Autopilot runs. A person checks once on Windows that fetch and push with a credential helper still
work.

## Alternatives considered

- Keep starting `git` by name: no change, the doubled processes stay (the earlier "no clear gain" note was measured
  without load).
- Start `mingw64\bin\git.exe` without the PATH change: hooks and helpers that need `usr\bin` tools could fail.
