# 0304. An npm exec server that names its package with --package is kept when the name is a plain registry name

## Status

accepted

## Date

2026-12-29

## Context

ADR 0284 leaves out a local MCP server whose launcher looks in the agent's worktree and cannot be checked. For `npm exec` only a
few options without a value were known before the package name, so the documented form `npm exec --package=a -- b` lost the
server (issue 1020). This form starts no shell. The owner decided on 2026-12-28 that `--package` is accepted for a plain
registry name only.

The issue also names `-p`. `npm exec` reads `-p` as `--parseable`; only `npx` reads it as `--package` (`npm help exec`).

This ADR extends ADR 0284; ADR 0284 is not edited and everything in it that is not named here holds.

## Decision

- Before `--`, `npm exec` takes `--package=<value>` and `--package <value>`.
- `-p` is not accepted: the server is left out, as before this decision.
- The value must be a plain registry name: `name` or `@scope/name`, with an optional `@version`. No other slash, no colon, no
  leading dot, no `${...}`, no whitespace, and no tarball name (`.tgz`, `.tar`, `.gz`, `.zip`). A path, `file:`, git, `github:`,
  URL or tarball value leaves the server out as before.
- A missing value (last argument, or followed by `--`) leaves the server out.
- `-c`, `--call` and every joined short form such as `-yc` are still left out, and so is a `${...}` argument.
- Only ASCII letters and digits count, and a value with a line break is not a plain name.
- With `--package` the first plain word, before or after `--`, is not a package but a command that npm hands to a shell. It
  must be there and be a plain program name: ASCII letters, digits, `.`, `_` and `-`, starting with a letter or digit and not
  ending with a dot. A path (also a full one), a URL, `@`, `=`, `:` or whitespace leaves the server out.
- The command is also left out when it is an interpreter, a shell or another launcher that is judged when started directly,
  `npx`, `npm` or `bun`; a word that a shell runs itself and that runs what follows it (such as `exec`, `eval` or `call`); or
  `true`, `false` or `null`, which npm can read as the value of the option before it.
- The arguments after the command, and `npm exec` without `--package`, are judged as before.
- The hint shown for a left-out `npm exec` server names the accepted forms.

## Consequences

Good: a project that names its package with `--package` keeps its server.

Bad: the check covers how the command is written, not which file then runs. npm looks for the program in the bin folder of
the named package first, then in `node_modules/.bin` of the working folder (the agent's worktree) and its parents, and PATH
comes last; on Windows the shell looks in the working folder itself before all of these. A package that is already installed
in the worktree is used instead of being fetched. This is not worse than `npm exec pkg`, which was accepted before. A program
found on PATH may itself read files of the working folder, as when it is written as the command of the server (ADR 0284).
The lists of programs and shell words are not complete. A project that writes `-p`, or a path as the command, still loses its
server.

## Alternatives considered

- Keep leaving out every `--package` form: safe, but loses a common documented form.
- Accept any value after `--package`: a path or tarball value would run code from the worktree, so it was rejected.
