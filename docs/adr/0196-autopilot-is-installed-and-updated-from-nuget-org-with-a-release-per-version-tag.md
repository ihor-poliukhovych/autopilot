# 0196. Autopilot is installed and updated from NuGet.org, with a release per version tag

## Status

accepted

## Date

2026-12-16

## Context

The README installed Autopilot from a clone with `dotnet pack` and `--add-source artifacts` ("no package feed yet").
`autopilot update` built every update from the head of main, so each installed build was a local one. Updates and
downgrades between local builds have broken a live install before (issues 315, 320 and 452), and a new user had to
clone and pack before the first run (issue 615).

## Decision

- The package `Autopilot` (tool command `autopilot`) is published on NuGet.org by `.github/workflows/release.yml`
  when a tag `vMAJOR.MINOR.PATCH` is pushed (or the workflow is started by hand on such a tag). The workflow builds,
  runs the fast tests, packs with the version of the tag, pushes the package and creates a GitHub release with the
  `.nupkg` attached.
- The push uses NuGet Trusted Publishing: the workflow asks GitHub for an OIDC token (`id-token: write`), the official
  `NuGet/login` action swaps it for a short-lived API key, and `dotnet nuget push --skip-duplicate` uses that key. No
  API key is stored in the repository or in a secret. The policy on NuGet.org names this repository and the file
  `release.yml`.
- `autopilot update` installs the newest stable release from NuGet.org (`dotnet tool update --global Autopilot`) and
  compares the version numbers, not commits. The earlier path (git pull, `dotnet pack`, install from the local
  package) stays as `autopilot update --from-clone` (and `--clone <folder>`, which also chooses the clone). The wait,
  force, copy of the previous package and rollback steps are the same for both sources.
- README and the guides install with `dotnet tool install --global Autopilot`.

## Consequences

Good: one command installs the latest release on a clean machine; `autopilot --version` prints the version of the tag;
a published package cannot be changed, so an update no longer depends on a local build; no secret can leak from the
workflow.

Bad: a release is a manual step (the owner pushes the tag); a version once pushed to NuGet.org cannot be replaced,
only unlisted.

Amended (issue 670): the UI banner, the Update button and `autopilot pool self-update` follow the same source rule as
`autopilot update`: the newest release on NuGet.org by default, the clone when it is asked for, when a clone was chosen
and remembered in the workspace, or when the running build is a clone build (its version has a `-main.` pre-release
part). The banner names the release version (feed) or the commits of main (clone).

Amended (issue 708, ADR 0205): a push to main also publishes the next patch version; a minor or major bump is still a
hand-pushed tag. The "release on every push to main" alternative below is no longer rejected.

## Alternatives considered

An API key in a GitHub secret: works, but a leaked key can publish as the owner; trusted publishing needs no stored
secret. A release on every push to main: creates a version per merge and ties users to main. Publishing to GitHub
Packages: needs a sign-in even to install, which defeats a one-command install.
