---
title: How an agent deletes a file
kind: feature
tags: [pipeline, policy, implementer]
status: current
updated: 2026-12-06
sources: [762]
roles: [implementer, reviewer]
---
# How an agent deletes a file

A role that may write files (the implementer) deletes one with `git rm <file>` (ADR 0049). The check is in
`ToolPolicyEvaluator.EvaluateGitRemove`.

## What is allowed

- `git rm [-q|--quiet] [--] <file>...`, one or more files.
- Each file must be inside the worktree, not under a protected path, and inside the writable paths: the same checks
  as the Write tool.

## What is denied

- Plain `rm`, `del` and anything else not on the command list.
- Folders (`git rm src`), patterns (`git rm src/*.cs`), paths with `..`, and every other option, `-r`, `-f` and
  `--cached` included.
- Any `git rm` by a role without writable paths, such as the reviewer and triage.

## Why it matters

Without it a reviewer finding such as "delete the duplicate file" could not be fixed, and the review loop repeated
until the task budget ran out (task 762). A reviewer may now ask for a deletion inside the writable paths and expect
it to be done; a deletion outside them still needs a person.
