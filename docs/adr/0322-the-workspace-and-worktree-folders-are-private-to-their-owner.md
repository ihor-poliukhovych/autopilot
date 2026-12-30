# 0322. The workspace and worktree folders are private to their owner

## Status

accepted

## Date

2026-12-29

## Context

The workspace folder holds the database, the run folders and the files of running agents. It was created with the default
umask, so its mode depended on the account's settings. A folder that holds such data is private to its owner by rule.

## Decision

Outside Windows, `PrivateFolder.Ensure` sets the workspace root to Unix mode 0700 each time the workspace is opened
(`Workspace.Open`), so a new folder is private and an existing one is repaired. The folder that holds the worktrees of a
repository, and the shared worktrees folder, get the same mode when any worktree is added (all four `GitClient` methods
that add one share one helper). When the mode cannot be set (the folder belongs to another user, the call throws) a warning
is written to the error output once for each process and path, and the command goes on. On Windows nothing is called.

## Consequences

Good: the workspace and the worktrees have one known mode, 0700, whatever the account's umask.

Bad: a workspace shared on purpose by several accounts through group access stops working; it needs a separate folder per
account. A workspace root that is a shared folder owned by someone else only gets a warning.

## Alternatives considered

- Set the mode only at creation: existing workspaces would stay readable.
- Fail the command when the mode cannot be set: a read-only or foreign folder would then block all work.
