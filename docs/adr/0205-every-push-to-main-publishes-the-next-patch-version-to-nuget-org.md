# 0205. Every push to main publishes the next patch version to NuGet.org

## Status

superseded by 0266

## Date

2026-12-16

## Context

ADR 0196 made a release a manual step: the owner pushes a tag `vMAJOR.MINOR.PATCH` and `.github/workflows/release.yml`
publishes it. Main moves many times a day, the tag was pushed late or not at all, and `autopilot update` offers only what
is on NuGet.org, so the installed tool lagged behind main. ADR 0196 named "a release on every push to main" as an
alternative and rejected it for creating a version per merge. The owner now wants that: the cost of a version is nothing
(a package cannot be changed, only unlisted) and a fix on main reaches the installed tool without a manual step (issue 708).

## Decision

- `release.yml` also runs on a push to `main`. It takes the highest stable tag `vX.Y.Z` (pre-release tags are ignored) and
  publishes `X.Y.(Z+1)`: it builds with that version, runs the fast tests, packs, pushes to NuGet.org and creates the
  GitHub release, as for a tag. The tag `vX.Y.(Z+1)` is made by the GitHub release on the pushed commit, only after the
  push to NuGet.org succeeded, so a failed test or push leaves no tag and no version, and the next push counts again from
  the same tag. A tag made with the workflow token starts no second run; the check "this commit already carries a version
  tag" is kept as well.
- A pushed tag `vMAJOR.MINOR.PATCH` (or a run started by hand on a tag) releases exactly that version, as before, and the
  tag must be on main. A minor or major bump is therefore still a hand-pushed tag, for example `v1.2.0`; the next push to
  main publishes `1.2.1`.
- A commit whose message contains `[skip release]` publishes nothing, and neither does a commit that already has a
  version tag.
- All runs share one queue (concurrency group `release`, no cancelling), so two pushes never compute the same version.
  While a run is going, only the newest waiting run is kept; the commits between are published with the newest one.
- The file name and the trusted publishing step (`NuGet/login`, no stored secret) do not change.

## Consequences

Good: the installed tool follows main without a manual step; a patch version is never forgotten; failed tests publish
nothing.

Bad: a version per merged change, including documentation-only changes unless the message says `[skip release]`; each
push to main costs a build and the fast tests on top of the pull request checks; a version once pushed cannot be
replaced, only unlisted. The workflow cannot be tried by a pull request (it does not run on `pull_request`); its first
real run is the first push to main after the merge.

Amended (when to bump): which number goes up.

- **Major** (`vX+1.0.0`) when updating asks something of the user: a command, flag, setting or API route is removed or
  renamed without a fallback that still works; the workspace or settings format changes without an automatic
  migration; a default changes so that an existing project behaves differently in a way the user must act on. Such a
  change is marked `!` and `BREAKING CHANGE:` in its commit (CONTRIBUTING.md), and the major tag is pushed before or
  with the first release that contains it.
- **Minor** (`vX.Y+1.0`) for a set of new user-visible abilities: `feat` commits that together change what a user can
  do (a new command, page, pipeline step or integration), not one small option. The maintainer's agent proposes it
  with the list of `feat` commits since the last minor; the owner agrees, runs `autopilot eval` and commits the report
  (`docs/eval-results/<version>.md`); then the tag is pushed.
- **Patch**: everything else, published by the push to main as above. A fix, a refactoring and documentation stay
  patch.

Other people run Autopilot with their own workspace (`autopilot.db`, settings, project files) and update from NuGet.org
at any time, possibly skipping versions. So every release must open a workspace left by any earlier release:

- A workspace database migration runs on its own at start, forward only, and never needs a person. A released
  migration is never edited, renumbered or removed; a fix is a new migration.
- An additive migration (a new table, a new nullable or defaulted column, a new index) may ship in a patch.
- A destructive one (drop or rename of a table or column, a type change, a rewrite of stored data) goes in two steps:
  first a release adds the new shape, writes both and reads the new one with a fallback to the old; the old shape is
  removed only in a later minor at the earliest. Dropping data a user may still need is a major.
- Settings (`autopilot.json` and the workspace settings): a new key is optional with a default; a renamed key keeps
  reading the old name for at least one minor; a key is removed only in a major.
- A migration comes with a test that opens a database at the previous released version and migrates it.
- After a migration an older build refuses the database (it is newer than the build), so a rollback of the tool also
  needs the database copy from before the migration. The release notes of a release with a migration say so.


## Alternatives considered

Keep the tag by hand (ADR 0196): the lag stays. Build the version from a counter or the commit count: breaks the
meaning of `vX.Y.Z` and the minor and major bump by tag. Create the tag first and let the tag push publish: a failed test
leaves a tag with no package, and the next push would skip a number.
