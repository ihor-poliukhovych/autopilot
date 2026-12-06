---
title: Git reads run in-process
kind: feature
tags: [git, performance, libgit2, windows, tests]
status: current
updated: 2026-12-06
sources: ['D-101']
roles: [implementer, reviewer]
---
# Git reads run in-process

`GitClient` answers reads of refs, commits, trees and config with LibGit2Sharp (`LibGitReader`) instead of starting
`git.exe`. Everything that changes the repository or the files still runs `git.exe`. The decision is ADR 0047
(D-101).

## What runs where

| In-process (libgit2) | `git.exe` |
|---|---|
| `GetCommitAsync`, `TryGetCommitAsync`, `GetTreeAsync` | worktree add, remove, prune, list |
| `BranchExistsAsync`, `GetCurrentBranchAsync`, `ListRemotesAsync` | add, reset, status, commit (the head after it is read in-process) |
| `ResolveBranchAsync`, `ResolveBaseAsync`, `GetCommitsBehindOriginAsync`, `CountCommitsAsync` | merge, merge abort, reset --hard |
| `IsAncestorAsync`, `ListFilesAtAsync` | diff, `GetChangesAsync` |
| `FindRepositoryRootAsync`, `GetRepositoryRootAsync` | fetch (skipped when the remote is not configured), push |
| `core.longpaths` before a worktree add | `ReadFileAtAsync`, `HasCommitMessageAsync`, `rev-parse --git-path` |

Callers that start `git` themselves (`GitClient.RunAsync` in the knowledge base branch, the integration service, the
analyzer, the doctor) are unchanged; each makes few calls.

## Rules the code keeps

- **Open per read.** Each read opens the repository and disposes it. A ref `git.exe` wrote a moment ago is seen, and
  no pack file stays open in a worktree or test folder that is about to be deleted (Windows refuses to delete an open
  file). Keeping the repository open would make a read about 1 ms instead of 20 ms but needs disposal everywhere.
- **git.exe is the source of truth.** A repository libgit2 cannot open (an extension it does not know, such as
  preciousObjects, which the tests use, or reftable) is remembered for the process and its reads go to `git.exe`. A read that
  fails inside libgit2 goes to `git.exe` for that call. A lookup that finds nothing asks `git.exe` again only where
  the method throws, so the exception carries git's own message.
- **A revision is peeled like `rev^{commit}` / `rev^{tree}`.** libgit2 understands branch and tag names, full refs,
  `origin/main`, hashes and short hashes, `HEAD~n`; it does not understand `@{-1}` or `:/text`, which Autopilot does
  not use.
- **A fetch from a remote that is not configured** returns git's first error line
  (`fatal: 'upstream' does not appear to be a git repository`) without starting git. A URL or a path as the remote
  still runs `git fetch`.
- `GIT_DIR` and `GIT_WORK_TREE` in Autopilot's own environment are not honoured by the in-process reads.

`GitClientInProcessReadTests` compares each read with `git.exe` on the same repository (local, remote-only and missing
branches, tags, short hashes, linked and detached worktrees, non-ASCII paths, an extension libgit2 refuses) and runs on
the CI matrix.

## Measured effect (6 Dec 2026, Windows, same computer)

Measured on main 259462f2, before D-098 (test repositories from a template) and D-100 (one reset per commit,
`core.longpaths` read once per client; see `git-processes-per-run.md`), so the numbers show this change alone.

| | Before | After |
|---|---|---|
| git starts, whole `Autopilot.Cli.Tests` (778 tests) | 11,917 | 7,356 |
| git starts in one pipeline test (`Every_step_of_a_run_is_stored`) | 50 (41 by the product) | 28 (20 by the product) |

Before the change, reads were 35 % of the git starts but only 22 % of git's wall time: they are the cheapest calls
(80 ms each on a quiet computer, 250 to 600 ms under load). The commit path (add, reset, status, commit) is 40 % of
git time and stays on `git.exe`. Three alternating pairs of the same 74 tests (pipeline, task and project commands)
took 85/66/146 s before and 63/101/124 s after: on a computer at 94 % CPU the noise was larger than the change, so the
time saved could not be shown there, only the process count. A Microsoft Defender exclusion for the test folders in `%TEMP%` saved more on the
same computer (19 min 43 s to 13 min 39 s for the whole project, one run each); that is a setting of the computer, not
of Autopilot.

## How it was measured

A temporary hook in `ProcessRunner.RunAsync` (never committed) appended each `git` start with its arguments, the
calling method and its wall time to the file named by an environment variable; the counts above come from a full run
of the test project with that hook, before and after.
