# 0305. A container image after docker run or podman run is not a path

## Status

accepted

## Date

2026-12-29

## Context

ADR 0284 leaves out a local MCP server whose argument looks like a relative path to nothing. A container image such as
`mcp/server` has a slash and was left out, a false alarm (issue 1003, split from 992). Two ways to loosen the check were
proposed: A, allow the image after `docker run` and `podman run`; B, a marker a person writes to say one argument of one server
is not a path. Ihor decided on 2026-12-28: A only, no marker, recorded in an ADR.

This ADR refines ADR 0284 and does not edit it.

## Decision

- When the command is `docker` or `podman` (bare name or full path) and the first argument is `run`, the first argument that is not
  an option and not the value of one is the image. It is passed on unchanged when it is a plain image name: letters, digits and
  `. _ - / : @`, starting with a letter or digit (so `ghcr.io/owner/repo:1.0` and `mcp/server` pass).
- The values of options that take one (`-v`, `--volume`, `--mount`, `--env-file`, `-e`, `--name`, `-w` and the like, as a separate
  argument or after `=`) are never the image and are judged as before. An option that is not known stops the search, so its value
  cannot be taken for the image.
- An image that starts with `.`, `/`, `\` or `~`, or that names a file or folder next to the `.mcp.json`, is judged as before.
- Arguments after the image, and every argument of another command or of docker or podman without `run` (`docker exec`), are
  judged as before.
- The launcher check, the script check and the shell check are unchanged and still apply to docker and podman servers.
- There is no per-server marker (B) and no new setting.

## Alternatives considered

- B, a per-server marker "not a path": rejected by the decision of 2026-12-28; it would need a place agents cannot write and would
  loosen the check for any argument.
- Allowing every slash value that looks like an image under any command: rejected; no other deny gets weaker.

## Consequences

- `mcp/server` after `docker run` no longer leaves the server out; a volume or env file with a relative path still does.
- A container image that is not a registry name (a local path to an archive, for example) is still left out.
