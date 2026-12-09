# 0141. A project can have its own Azure CLI config folder

## Status

accepted

## Date

2026-12-09

## Context

With `"auth": "az"` every project used the machine's default Azure CLI sign-in (`~/.azure`). A valid sign-in of the wrong
identity answers with an empty list and no error (issue #397, [ADR 0140](0140-an-empty-tracker-list-keeps-the-open-copies.md)
only softens the effect). A project needs its own sign-in without changing the sign-in of the whole computer.

## Decision

An optional setting `azureConfigDir` in the Azure DevOps module settings names a folder. `AzureCliLauncher` passes it as
`AZURE_CONFIG_DIR` in the child environment of every `az` run for that project: the token (`AzureCliTokenProvider`), the
import and `autopilot ado mcp`. Empty or missing: the variable is left out and `az` uses `~/.azure`, as before.
`AZURE_CORE_ONLY_SHOW_ERRORS` and the cleared Python variables are unchanged.

The value must be an absolute path (a leading `~` is expanded to the home folder) and outside the project folder, so
the token cache never lands in the repository; otherwise the settings report a problem that names the key. When the
token cannot be read, the error names the folder in use and says to set `AZURE_CONFIG_DIR` to it and run `az login`; it
never holds a token. `autopilot doctor` shows the folder in use for a project with auth `az`.

The setting is a folder name, not a secret. No token is stored by Autopilot; `az` keeps it in that folder as before.

## Consequences

Good: a project can use a separate `az` identity; the doctor line and the error name the folder.

Bad: the person signs in once per folder. A folder is a user-level cache, so anyone who can read it can use the sign-in.

## Alternatives considered

A computer-wide `AZURE_CONFIG_DIR` in the environment: it cannot differ per project.

A folder inside the project: refused, the cache would sit in the repository.
