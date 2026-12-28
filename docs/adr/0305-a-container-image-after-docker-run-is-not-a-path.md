# 0305. A container image after docker run or podman run is not a path

## Status

accepted

## Date

2026-12-29

## Context

ADR 0284 leaves out a local MCP server whose argument looks like a relative path to nothing. A container image such as
`mcp/server` has a slash and was left out, a false alarm (issue 1003, split from 992). Two ways to loosen the check were
proposed: A, allow the image after `docker run` and `podman run`; B, a marker a person writes to say one argument of one server
is not a path. The owner decided on 2026-12-28: A only, no marker, recorded in an ADR.

This ADR refines ADR 0284 and does not edit it.

## Decision

- The exception holds when the command, as the file writes it, is `docker` or `podman` (with `.exe` or without), as a bare name or a
  full path, and the first argument is `run`. A relative path, a batch file or a `${NAME}` as the command gets no exception.
- The first argument after `run` that is not an option and not the value of one is the image. It is passed on unchanged when it is a
  registry image reference, `[host[:port]/]component[/component…][:tag][@algorithm:hex]`: components of lower-case letters and
  digits with single `.`, `_`, `__` or dashes between them, a port of digits, a tag of at most 128 characters. So `mcp/server` and
  `ghcr.io/owner/repo:1.0` pass.
- An image with one of these transports before its first colon leaves the server out, with or without a slash: `dir`, `docker`,
  `docker-archive`, `docker-daemon`, `oci`, `oci-archive`, `containers-storage`, `ostree`, `sif`, `tarball`.
- Anything else in the image position, and a reference that names a file or folder next to the `.mcp.json`, is judged as any
  argument.
- The values of options that take one (`-v`, `--volume`, `--mount`, `--env-file`, `-e`, `--name`, `-w` and the like, as a separate
  argument or after `=`) are never the image and are judged as before. An option that is not known stops the search, so its value
  cannot be taken for the image.
- Arguments after the image, and every argument of another command or of docker or podman without `run` (`docker exec`), are
  judged as before.
- The launcher check, the script check and the shell check are unchanged and still apply to docker and podman servers.
- There is no per-server marker (B) and no new setting.

## Consequences

Good: a server that runs a registry image with `docker run` or `podman run` is no longer left out for the slash in the image name.

Bad: a volume or env file with a relative path still leaves the server out, and so does an image that is not a registry reference.
The official `docker` image with a tag has to be written with its host, `docker.io/library/docker:<tag>`, because `docker:` is a
transport. After an option that Autopilot does not know, or a short option with its value attached, the image is not looked for:
every argument is judged as before this decision. The list of transports has to follow
podman.

## Alternatives considered

- B, a per-server marker "not a path": rejected by the decision of 2026-12-28; it would need a place agents cannot write and would
  loosen the check for any argument.
- Allowing every slash value that looks like an image under any command: rejected; no other deny gets weaker.
