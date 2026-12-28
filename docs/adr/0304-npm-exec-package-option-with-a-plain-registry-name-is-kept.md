# 0304. An npm exec server that names its package with --package or -p is kept when the name is a plain registry name

## Status

accepted

## Date

2026-12-29

## Context

ADR 0284 leaves out a local MCP server whose launcher looks in the agent's worktree and cannot be checked. For `npm exec` only a
few options without a value were known before the package name, so the documented forms `npm exec --package=a -- b` and
`npm exec -p a -- b` lost the server (issue 1020). These forms start no shell. The owner decided on 2026-12-28 that they are
accepted for a plain registry name only.

This ADR extends ADR 0284; ADR 0284 is not edited and everything in it that is not named here holds.

## Decision

- Before `--`, `npm exec` takes `--package=<value>`, `--package <value>` and `-p <value>`.
- The value must be a plain registry name: `name` or `@scope/name`, with an optional `@version`. No other slash, no colon, no
  leading dot, no `${...}`, no whitespace, and no tarball name (`.tgz`, `.tar`, `.gz`, `.zip`). A path, `file:`, git, `github:`,
  URL or tarball value leaves the server out as before.
- A missing value (last argument, or followed by `--`) leaves the server out.
- `-c`, `--call` and every joined short form such as `-yc` are still left out, and so is a `${...}` argument.
- The hint shown for a left-out `npm exec` server names the accepted forms.

## Alternatives considered

- Keep leaving out every `--package` form: safe, but loses a common documented form.
- Accept any value after `--package`: a path or tarball value would run code from the worktree, so it was rejected.

## Consequences

- A project that uses `--package` or `-p` keeps its server.
- The package is still fetched from the registry by npm; the check only ensures that nothing in the worktree is run.
