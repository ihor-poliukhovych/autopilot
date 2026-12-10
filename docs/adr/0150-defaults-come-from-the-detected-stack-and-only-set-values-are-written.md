# 0150. Defaults come from the detected stack and only set values are written to autopilot.json

## Status

accepted

## Date

2026-12-10

## Context

Setting up an Nx/Angular project on Azure DevOps (issue 450) wrote `spec.uiPaths` = `src/Autopilot.Web/wwwroot/**`,
Autopilot's own folder, into the project's `autopilot.json`. `roles.redTest.allowedCommands` and
`roles.reviewer.allowedCommands` kept the built-in `dotnet` commands although only the implementer got the commands of
the detected stack. Every save also wrote the whole config, so untouched built-in defaults ended up in the file and
froze there.

## Decision

- The analysis applier gives the red-test and reviewer roles the same stack commands as the implementer (the reviewer
  adds `git log` and `git show`). A .NET project gets exactly the old lists. For a recognised stack that is not .NET,
  `spec.uiPaths` holds the UI files of that stack (Node: html, css, scss, tsx, jsx, vue) or is empty.
- The built-in `spec.uiPaths` default is empty and stack-neutral. Autopilot's own project must list its
  `src/Autopilot.Web/wwwroot/**` paths in its settings; a person adds them, since `.autopilot/**` is protected.
- `ConfigLoader.Save` and `SaveFile` write only what was set: a value equal to its built-in default is left out unless
  the file already holds that key. Reading the sparse file with `Parse` gives the same config, because `Parse` merges
  the file over the defaults.
- `spec.uiPaths` never keeps an entry that starts with `src/Autopilot.` unless the project folder is Autopilot's own
  (it has `src/Autopilot.Web`), including when the file already holds one.

## Alternatives considered

- Keep writing the whole config and only fix the three wrong values. Rejected: untouched defaults would still freeze
  in the file.
- Write defaults in a separate file. Rejected: `Parse` already merges the file over the defaults, so a sparse file
  needs no second file.

## Consequences

- A later change of a built-in default reaches projects that never set that value.
- A value a person sets back to its default stays in the file only when it was there before.
- A new project's `autopilot.json` is short and shows what was chosen for it.
