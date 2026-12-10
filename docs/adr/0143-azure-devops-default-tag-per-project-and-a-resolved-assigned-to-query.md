# 0143. Azure DevOps gets a default tag per project and an "assigned to" query with the resolved identity

## Status

accepted

## Date

2026-12-10

## Context

A person who connects Azure DevOps had to write WIQL by hand and could not see which account the sign-in is. With
`"auth": "az"`, `@Me` is whoever is signed in to the Azure CLI of that process, so the same query could select another
person's items. Two Autopilot projects on one Azure DevOps project took the same default tag `autopilot`.

## Decision

- A newly set-up Azure DevOps project stores `queryTag` `autopilot-<project key>`. Projects that are already set up keep
  what they store; the code default `autopilot` stays for a project with no stored tag.
- The page offers three presets: the tag (default), the items assigned to the signed-in account, and custom WIQL.
- The "assigned to" preset writes the identity from `_apis/connectionData` (the account name, else the display name) into
  the query, never `@Me`.
- The built-in queries leave out the project's `doneStates`, or the built-in list of ADR 0115 when none are set. This is
  the same list the import already applies to the items it reads.
- "Preview work items" reads like the import does (at most `maxItems`, without finished items), on top of the saved
  settings, so both give the same count for the same settings.

## Consequences

Good:

- A stored "assigned to" query keeps naming the same person when the sign-in changes.
- Two Autopilot projects on one Azure DevOps project do not take each other's items by default.

Bad:

- A project with no stored `query` and its own `doneStates` now sends those states in the WIQL instead of
  `Closed`, `Done`, `Removed`.
- The preview shows no more than `maxItems` items, where it used to count up to 200.
- Showing the account sends the token to the `organizationUrl` host as soon as the Azure DevOps fields are filled in,
  not only on a button press.

## Alternatives considered

- Keep `@Me` in the "assigned to" query: not chosen, because its meaning changes with the sign-in of the process.
- Keep one default tag `autopilot` for every project: not chosen, because two projects would take the same items.
- Change the code default tag for existing projects too: not chosen, because it would silently change which items they
  import.
