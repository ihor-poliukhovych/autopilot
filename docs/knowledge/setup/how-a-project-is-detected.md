---
title: How the add-project flow detects a project's settings
kind: feature
tags: [setup, wizard, detection, node, monorepo]
status: current
updated: 2026-11-29
sources: [328, 329, 327, 325, 691]
roles: [implementer, reviewer]
---
# How the add-project flow detects a project's settings

`ProjectAnalyzer` (in `src/Autopilot.Core/Analysis/`) reads the repository and proposes every setting with
the file or rule behind it and a confidence. It runs no model and changes nothing. The wizard shows the
evidence next to each field; the person can change every value.

## Base branch

The proposal is the branch a rules document names ("branch from develop", "pull requests into develop"),
else a long-lived branch that gets clearly more merges than origin/HEAD, else origin/HEAD, main or master.
The other long-lived and release branches are the other choices; with more than one long-lived branch the
confidence is medium and the wizard asks (D-026, part 4).

## Which files are read

Detection reads the files of the base commit, not the working tree, so what is detected is what the checks
and runs build. The base commit is `origin/<base>` when the local branch is behind it and has no commit of
its own, else the local branch (D-026, part 3). The wizard shows it as "Files read from". Before the first commit
with files, the folder itself is read, with a warning.

## Build and test commands

- **.NET, Python, Go, Rust, Maven, Gradle:** the standard commands of the stack (solution file, pytest, ...).
- **Node:** the package manager comes from `packageManager` in `package.json`, else from the lock file
  (pnpm, yarn, bun, npm). The install (`npm ci`, `pnpm install --frozen-lockfile`, ...) is part of the build
  command only; the test command runs after it in the same checkout, so the install runs once (D-026, part 1).
- **Workspace tool:** with `nx.json`, `turbo.json` or `lerna.json`, a missing root script, or one like
  `nx build` (no project name), becomes the tool's run over every project (`npx nx run-many -t build`), at
  medium confidence, with the "affected" command as another choice. A `prebuild` script runs first.
- **Checks:** `lint`, `typecheck` (and similar names) and `format:check` scripts are appended to the build
  command and listed as "In the build" in the wizard. Remove the ones the team's pull request check does
  not run.
- The doctor's test check is a warning when the output does not say how many tests ran.

## Writable and risk paths

- **Writable:** the conventional source and test folders of each stack. For Node also every workspace
  folder (`workspaces` in `package.json`, `pnpm-workspace.yaml`, `lerna.json`) and `libs/`, `projects/`.
  A warning names the top folders that were left out, so the person can add them (D-026, part 2).
- **Risk:** files that always need a person (manifests, lock files, pipelines, settings, secrets,
  migrations, infrastructure). A repository without .NET gets no .NET-only rules and guards folders named
  `auth` and `security` instead of every file whose name contains "Auth" or "Security". Front-end rules
  cover package manager, workspace tool, compiler, lint and formatter settings, git hooks and Node version
  pins. Each pattern says how many files it matches now.
