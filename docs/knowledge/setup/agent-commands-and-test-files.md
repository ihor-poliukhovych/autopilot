---
title: What the agent may run, which files are tests, and which tools are checked
kind: feature
tags: [setup, wizard, doctor, gate, front-end, policy]
status: current
updated: 2026-11-29
sources: [333, 334, 339]
roles: [implementer, reviewer]
---
# What the agent may run, which files are tests, and which tools are checked

When a project is added, the analysis reads the stack from the folder and fills three settings from it
(D-027). A folder with only .NET, or with nothing recognised, gets the old defaults.

## Implementer commands (`roles.implementer.allowedCommands`)

A shell command runs when it equals a line or starts with it followed by a space. The configured build
and test command lines are always allowed on top.

| Stack | Allowed |
|---|---|
| .NET | `dotnet build`, `dotnet test` |
| Node, npm | `npm ci`, `npm install`, `npm run`, `npm test`, `npx <tool>` |
| Node, pnpm | `pnpm install`, `pnpm run`, `pnpm test`, `pnpm exec`, `pnpm exec <tool>` |
| Node, yarn | `yarn install`, `yarn run`, `yarn test`, `yarn <tool>` |
| Node, all | `node`, the `lint` / `typecheck` / `check` / `format` / `e2e` scripts |
| every project | `git diff`, `git status` |

`<tool>` is tsc (typescript or tsconfig.json), eslint, prettier, vitest, jest, playwright, cypress, nx,
turbo, lerna, vue-tsc or biome, when package.json or a config file names it. The package manager comes
from the `packageManager` field, else the lock file.

## Test files (`gate.testPaths`)

Node: `**/*.test.*`, `**/*.spec.*`, `**/__tests__/**`, `**/__snapshots__/**`, `**/__mocks__/**`,
`**/e2e/**`, `**/cypress/**`, `**/test/**`, `**/tests/**`. Only patterns that match a file today are kept
(the evidence says how many). When none matches, the usual spec patterns are proposed with low confidence
and the analysis warns that a test change cannot be met yet. .NET keeps `tests/**`, `**/*Tests/**`,
`**/*Tests.cs`, `**/*Test.cs`.

## Tool checks (doctor and the wizard's Agent step)

Only the tools the stack needs: `dotnet` for .NET; `node` and the package manager for Node; python, go,
cargo, mvn or gradle for those stacks; always git and claude. The required range for node comes from
`engines.node`, `.nvmrc`, `.node-version` or `node-version:` in the pipeline files; for the package
manager from `packageManager` or `engines`. A version outside the range is a warning.

Doctor also warns on `agent commands` when the implementer may run none of the stack's commands, and on
`test files` when a test change is required but no file matches the patterns.

Code: `src/Autopilot.Core/Analysis/StackProfile.cs`, the checks in `DoctorCommand.cs`.
