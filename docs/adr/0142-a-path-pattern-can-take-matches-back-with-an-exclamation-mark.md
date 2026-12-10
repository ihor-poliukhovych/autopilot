# 0142. A path pattern can take matches back with an exclamation mark

## Status

accepted

## Date

2026-12-10

## Context

The default risk path `**/*Auth*.cs` also matched `AuthorSummaryReport.cs` and `AuthorSearch.cs`, so the agent could not write
them (issue #441). In the library-catalogue eval, case e10 was rejected for that reason and passed without reaching the gate
limits it tests. The glob engine has no word boundaries, so one pattern cannot say "Auth, but not Author".

## Decision

In every path pattern list, a pattern that starts with `!` takes matches back. The patterns are read in order and the last one
that matches the path decides, as in `.gitignore`. A list without `!` behaves as before (any match counts).

The default risk paths and the Sensitive approval tier use it: `**/*Auth*.cs`, `!**/*Author*.cs`, then `**/*Authorit*.cs`,
`**/*Authoriz*.cs` and `**/*Authoris*.cs` again, so Authority and Authorization stay guarded while Author does not. The same
holds for the `*Auth*` folders. A project that wrote its own list is not changed.

## Consequences

Good: authentication files stay protected; Author files are writable. Projects can use `!` in `writablePaths`, `riskPaths` and
other lists.

Bad: order in a list now matters when it holds `!` patterns. `riskPaths` and the protected paths are joined into one list in
some places, so a `!` pattern in `riskPaths` is overridden by any later include that matches.

## Alternatives considered

An explicit list of Auth names: never complete (AuthService, AuthHandler, UserAuthGuard...).

A regular expression: the config uses globs everywhere, and a second syntax would need its own validation.
