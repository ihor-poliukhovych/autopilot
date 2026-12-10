# 0149. Doctor names the signed-in account and saves its last result

## Status

accepted

## Date

2026-12-10

## Context

With `"auth": "az"` the account behind the token can be a developer's own admin account, not an agent identity.
`autopilot doctor` checks that the agent identity lacks five repository rights and advised setting each to Deny.
For a person that advice would lock them out of their own repository. Separately, the setup checklist item
"Doctor passes" was green while doctor reported failed checks, because it only read the config and the build
and test warning (issue 449).

## Decision

Doctor reads the account Azure DevOps sees (the connection data call) and prints it as the check "Signed-in account".
When that account is a person (its descriptor starts with `aad.`, `msa.` or `win.`), the five-rights check still
fails, but the advice names the account and says to use a separate identity for the agent; it never says to deny
the right. For a service principal, a service identity or an unknown account the advice stays "set to Deny".
Doctor saves the time and the failed count of its last run in the project's workspace folder
(`doctor-last-run.json`). The checklist item "Doctor passes" is green only when that run had no failed checks,
and says doctor has not run yet when there is no saved run.

## Consequences

Good: doctor no longer tells a person to lock themselves out, and the checklist cannot show a pass that doctor
did not give.

Bad: one more Azure DevOps request per doctor run; a new project shows the item open until doctor runs once.

## Alternatives considered

Dropping the five-rights check for people: it would hide a real risk (an agent that can bypass policies).
Running doctor from the checklist: it can take long (build and test) and needs the CLI context.
