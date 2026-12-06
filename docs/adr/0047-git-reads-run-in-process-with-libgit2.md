# 0047. Git reads run in-process with libgit2

## Status

accepted

## Date

2026-12-06

## Context

`GitClient` started one `git.exe` for every operation. On the Windows computer that runs the pool, a process start
costs 80 ms when the computer is quiet and 250 to 600 ms under load, and one run of `tests/Autopilot.Cli.Tests`
started 11,917 git processes. A pipeline run starts 41 of its own: ref lookups (`rev-parse <ref>^{commit}`,
`show-ref`), the repository root, `ls-tree`, `config --get`, `rev-parse HEAD` after each commit, besides the commits,
worktrees and diffs. Reads were 35 % of the starts and 22 % of git time in the tests (they are the cheap calls).
D-101 in `DECISIONS.md` has the short form; the measurements are in
`docs/knowledge/pipeline/git-reads-in-process.md`.

## Decision

`GitClient` reads refs, commits, trees, config and the repository root in-process with LibGit2Sharp
(`LibGitReader`): commit and tree lookups, branch existence, the current branch, remotes, `ls-tree`, counts
(`rev-list --count`), ancestry (`merge-base --is-ancestor`), `core.longpaths`, the head after a commit or merge, and
whether the remote of a fetch is configured. Each read opens the repository and closes it again.

Everything that changes the repository or the files stays on `git.exe`: worktrees, add, reset, status, commit, merge,
diff, fetch and push. `git.exe` stays the source of truth: a repository libgit2 cannot open (an extension it does not
know, such as reftable or preciousObjects) has its reads answered by `git.exe` for the rest of the process, and so does
a read that fails inside libgit2. Error texts still come from `git.exe`: a read that finds nothing asks it again only
where the method throws, so the message is git's.

## Consequences

Good: a read costs about 20 ms instead of a process start; a pipeline run starts about half the git processes, and
reads no longer wait behind other processes on a busy computer. The public API of `GitClient` did not change.

Bad: Autopilot ships libgit2's native library for each platform (LibGit2Sharp.NativeBinaries: Windows, Linux with
glibc and musl, macOS), which makes the tool package several MB larger. libgit2 is GPLv2 with the linking exception,
which allows shipping it with an MIT program; LibGit2Sharp is MIT. LibGit2Sharp releases are slow, and libgit2 can
differ from git on less common setups; `GitClientInProcessReadTests` compares every read with `git.exe` on the CI
matrix (Windows, Linux, macOS). `GIT_DIR` and `GIT_WORK_TREE` in Autopilot's own environment are not honoured by the
in-process reads.

## Alternatives considered

- One long-lived `git cat-file --batch` process per repository: serves only object and ref reads (no config, root,
  ancestry or counts) and needs a process pool with restarts and serialised access.
- Keeping each repository open in libgit2: about 1 ms per read instead of 20, but `GitClient` would hold file handles
  (packs) that stop Windows from deleting worktrees and test folders, and it would need disposal at 15 call sites.
- Only removing redundant calls: `worktree prune` after every remove also clears records of worktrees whose folders
  were deleted outside git, and the pool reuses worktree paths, so it stays; the other redundant calls (one `reset`
  per commit, `core.longpaths` read once per client) were D-100.
- Reading git's files by hand (refs, packed-refs, config): reimplements git and its edge cases.
