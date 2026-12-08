# 0085. Releases can come from branches that match a pattern

## Status

accepted

## Date

2026-12-08

## Context

A project defines its releases by hand in `releases.items` (DECISIONS.md, task 198). Teams that cut a branch
for every release (`release/2026.1`, `release/2026.2`) then have to copy each new branch into the settings.
The first slice named this as left for later.

## Decision

1. **`releases.branchPattern`** is an optional string, unset by default: a git ref glob with exactly one `*`,
   for example `release/*`. An empty value, whitespace, characters git refuses in a ref, or a pattern with no
   `*` or more than one is a settings problem, reported with the other release problems. The Settings
   "Releases" section has a text field for it; an empty field removes the setting.
2. **With a pattern**, the release list also holds one release for every branch of `origin` that matches.
   The name is the part the `*` matched (`2026.1` for `release/2026.1`; the `*` does not cross a `/`), the
   branch is the full branch name and the state is `upcoming`. The branches are the remote-tracking refs the
   repository already has, read with libgit2 and without network access, behind `IRemoteBranchReader` so
   tests give a fixed list. A branch that is not fetched yet is not listed.
3. **A release defined by hand wins** over a discovered one with the same name or the same branch.
   Discovered releases are never current and never the default for new tasks: only a person sets those, and
   the default must name a hand-defined release.
4. **In Settings** discovered releases are listed read only, marked "from branch", and are not part of what
   the section saves. A task can still be put in one with a `release:<name>` label, and a run of such a task
   builds on its branch.
5. **Without a pattern nothing changes**: the list is exactly the hand-defined one.

## Consequences

Good: a new release branch shows up without editing the settings. Nothing is read from the network and the
person keeps control of the current release and the default.

Bad: the list depends on what the clone has fetched, so a new branch appears after the next fetch. One `*`
only; a name cannot be built from two parts.

## Alternatives considered

Asking the remote with `git ls-remote` on every request: always current, but it needs network and credentials
in the web page. Reading releases from tracker iterations: out of scope, a person decides whether that is wanted.
Letting a discovered release become current when it is the newest: the current release decides what the whole
UI shows by default, so a person sets it.