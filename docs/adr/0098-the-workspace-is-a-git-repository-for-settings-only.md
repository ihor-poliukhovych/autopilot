# 0098. The workspace is a git repository for settings only

## Status

accepted

## Date

2026-12-08

## Context

A project's `projects/<key>/autopilot.json` in the workspace was overwritten in place. There was no history and no undo,
so people kept hand-made copies next to it (`autopilot.json.bak-before-<change>`), and when a change broke the pool
nobody could see what changed or when. The file is written from several places at once: the web Settings page,
`pool settings`, intake, the KB context migration, `project add`, `project import-local` and the setup in the web UI.
ADR 0006 already says secrets never go into settings files.

## Decision

The workspace folder is a local git repository that tracks only settings (`WorkspaceHistory` in
`src/Autopilot.Core/Workspace`). The tracked files are listed once in `WorkspaceHistory.TrackedPatterns`
(`projects/*/autopilot.json`, `projects/*/kb-starters.json`); a `.gitignore` written by Autopilot excludes the database,
pid and log files, `.bak*` files and the task, output and report folders of each project. There is no remote and nothing
is pushed.

- Every writer of a workspace project's `autopilot.json` calls `WorkspaceHistory.WriteSettings`: `ProjectSettingsService`
  (`Save`, `Replace`, `RemoveKey`), `ConfigLoader.SaveFile` and the Autopilot-mode migration. It writes the file and makes
  one commit `settings(<key>): <changed top-level keys>`, under a workspace lock file; a busy `index.lock` is waited out
  for a few seconds. The commit uses the machine's git identity, else `Autopilot <autopilot@localhost>`. A save that
  changes nothing makes no commit.
- A project whose settings live in its own repository (`<repo>/.autopilot/`) is skipped.
- Before the file is written, the string values of the new JSON are checked with the secret patterns of
  `SecretRedactor` (`ContainsSecret`: keys, tokens, connection strings, credentials; not its path, host, e-mail or IP rules).
  Key names are never judged, so `maxTokens` is fine. A match refuses the save with a `SettingsInvalidException` that
  names the key; nothing is written.
- A failed commit never fails the save: the file is saved, the error is logged and kept in `settings-history.error`, and
  `autopilot doctor` warns "workspace settings are not versioned" with the reason.
- The first start on an existing workspace (CLI command, web UI start, or the first save) runs `git init`, writes
  `.gitignore` and makes one commit `settings: initial import`. Existing `.bak*` files stay where they are, untracked.
- `autopilot workspace history` lists the commits; `autopilot workspace restore <commit> --project <key>` shows the diff
  and, with `--yes`, writes the old file back through the normal save path (validation and secret check) as a new commit
  `settings(<key>): restore <hash>`. History is never reset or rewritten. The Settings page shows the last change and the
  last 20 commits with their diffs, read only.
- `project rename` commits the folder move as `settings: rename <old> to <new>`; the history of the new key follows the file
  across it.

The commits are made in-process with LibGit2Sharp (already a dependency), so the settings history does not need the
`git` program.

## Consequences

Good: every settings change has a time, a name and a diff, and can be undone; the hand-made `.bak` copies are not needed.
A token can no longer be committed by accident.

Bad: a workspace folder now has a `.git` folder; a secret already in a file is not removed from earlier commits by
anything here (there is none to remove, as the check runs before the first write). Settings of a repository-local
`.autopilot/` get no history from Autopilot.

## Alternatives considered

Copy the file to a numbered backup on each save: no diff, no names, grows without a limit. Track the whole workspace in
git: the database and run output change constantly and do not belong in history. Run the `git` program for the
commits: it fails when git is missing, and the history is a convenience that must not depend on it.
