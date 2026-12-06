# 0049. The implementer may git rm files inside its writable paths

## Status

accepted

## Date

2026-12-06

## Context

The implementer writes with Write and Edit and runs only the configured commands and read-only git. It had no way to
delete a file: `rm` and `git rm` were denied, and an empty file written over it is still a file. Task 762 looped for
about five hours: its reviewer asked to delete a duplicate decision record, the implementer answered that it could not,
and the next review round asked again.

## Decision

The tool policy allows `git rm [-q|--quiet] [--] <file>...` for a role that has writable paths and a write tool. Every
path passes the checks of the Write tool: inside the worktree, not protected, inside the writable paths. Folders,
patterns (`*`, `?`, `[`), `..` and every other option (`-r`, `-f`, `--cached`) are denied. Roles without writable
paths, such as the reviewer, are denied.

## Consequences

Good: a reviewer finding that asks to delete a file can be fixed, so the loop of task 762 cannot come back for that
reason. Deleting a file is the same right as overwriting it, so no path becomes writable that was not.

Bad: the policy has a second command parser next to the prefix list, and a change to Write checks must be made in
both places.

## Alternatives considered

- Allow plain `rm`: it takes folders and `-r` and is harder to check than a git subcommand with a short option list.
- A Delete tool of our own: more code for the same right, and Claude would need a tool it does not have built in.
- Let the harness delete files the implementer lists in its output: a second channel for changes that the reviewer
  and the tool call counter do not see.
