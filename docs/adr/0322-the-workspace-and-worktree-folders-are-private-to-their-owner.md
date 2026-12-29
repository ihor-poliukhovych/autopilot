# 0322. The workspace and worktree folders are private to their owner

## Status

accepted

## Date

2026-12-29

## Context

The workspace folder was created with the default umask. On a shared Linux or macOS computer whose home folders others can
read, another account could read `autopilot.db`, the `mcp.json` of a running agent and the run logs.

## Decision

Outside Windows, `PrivateFolder.Ensure` sets the workspace root to Unix mode 0700 each time the workspace is opened
(`Workspace.Open`), so a new folder is private and an existing one is repaired. The folder that holds the worktrees of a
repository, and the shared worktrees folder, get the same mode when a worktree is added (`GitClient.AddWorktreeAsync`).
When the mode cannot be set (the folder belongs to another user, the call throws) a warning is written to the error
output and the command goes on. On Windows nothing is called.

## Consequences

Good: other local accounts cannot list or read the workspace or the worktrees.

Bad: a workspace shared on purpose by several accounts through group access stops working; it needs a separate folder per
account. A workspace root that is a shared folder owned by someone else only gets a warning.

## Alternatives considered

- Set the mode only at creation: existing workspaces would stay readable.
- Fail the command when the mode cannot be set: a read-only or foreign folder would then block all work.
