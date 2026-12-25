# 0265. On Windows, git starts the real git.exe, not the Git\cmd wrapper

## Status

accepted

## Date

2026-12-25

## Context

Git for Windows puts `Git\cmd` on the PATH. The `git.exe` there is a small wrapper that starts
`Git\mingw64\bin\git.exe`, so every `git` start by name made two processes. Measured under full gate load (issue #907):
about 400 `git.exe` processes in 30 seconds, most of them with the wrapper as parent; `git --version` took 384 and
334 ms through the wrapper and 150 and 129 ms directly.

The wrapper also prepares the environment that hooks (shell scripts) and credential helpers run in: it sets
`MSYSTEM=MINGW64` and puts `mingw64\bin`, `usr\bin` and the user's `bin` folder first on the PATH. Measured with a
pre-commit hook on Git 2.54.0.windows.1, the real `git.exe` started without the wrapper:

- with `MSYSTEM` not set, sets this up itself, but puts the user's `bin` folder before `mingw64\bin` and `usr\bin`;
- with `MSYSTEM` already set, sets up nothing, and the hook does not start at all (`cannot spawn`).

## Decision

`GitExecutable` (`src/Autopilot.Core/Process`) resolves the real git once per process. On Windows, when the first
`git.exe` in a fully qualified PATH folder sits in a folder `Git\cmd` and `..\mingw64\bin\git.exe` exists, a start whose
program name is `git` uses that file. The child gets what the wrapper would have set: `MSYSTEM=MINGW64`, and a PATH that
begins with `mingw64\bin`, `usr\bin` and `%HOME%\bin`, ahead of the PATH it had. With these the environment inside the
hook was the same as through the wrapper: in PATH, git's own `git-core` folder, `mingw64/bin`, `usr/bin`, the user's
`bin`, then the folders of the PATH it had.

Relative PATH folders are skipped, because they depend on the current folder, which can be a repository. The file is
checked before each start: when it is gone (git was uninstalled or moved), `git` is started from the PATH.

`ProcessRunner.RunAsync` applies this to every start, so all `RunAsync("git", ...)` calls use it. The product's direct
starts (StallTracker, FolderIndex, KbCommand) and the test helpers use `GitExecutable.Start`. When the real file is not
found, and on Linux and macOS, `git` is started from the PATH as before. Callers and test fakes still say `git`; only
the start changes, so fakes that match the program name keep working.

Left out: command lines run by `ShellRunner` (the project's build and test commands, hooks and other configured
commands, and the version checks of `doctor`). There the shell finds `git` inside a text that the project or a person
wrote, so they still go through the wrapper. Changing them would mean rewriting that text or changing the PATH that
everything in the command sees.

## Consequences

Good: one process per git call instead of two on Windows, in the product and in the test helpers. A hook runs in the
same environment as through the wrapper. Tests on every system fail when a call site stops using the resolver.

Bad: the environment setup is a copy of the wrapper's and has to follow it if Git for Windows changes it. A Git for
Windows install with another layout keeps the old behaviour. A git installed in another folder while Autopilot runs is
used directly only after a restart.

## Alternatives considered

- Keep starting `git` by name: no change, the doubled processes stay (the earlier "no clear gain" note was measured
  without load).
- Start `mingw64\bin\git.exe` without the environment setup: hooks fail when the parent process has `MSYSTEM` set.
