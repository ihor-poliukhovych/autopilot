# 0109. Agents and gate commands run as a separate local Windows user

## Status

proposed

## Date

2026-12-08

## Context

Agent runs (`claude -p`) and the build and test commands of the agents and the merge gate run as the person who
started Autopilot. The PreToolUse hook limits the agent's tools, not the code the agent writes. The Claude Code
sandbox does not run on native Windows, so there only the hook applies (see the threat model in
[docs/UI.md](../UI.md)). The roadmap names a separate operating-system user as the real boundary. The five options
(a separate local Windows user, WSL2 with bubblewrap, Docker Desktop, Windows Sandbox, the Claude Code sandbox)
are compared in [docs/design/sandbox-options.md](../design/sandbox-options.md). None of them was tried on a machine.

## Decision

Proposed: run the agents and the gate's build and test commands as a separate, non-administrator local Windows user.
The person's profile, the workspace and the person's credentials are not readable by that user. The decision is
not accepted until the owner answers the open questions in the design document (a second sign-in, how the user is
started, where the executable and toolchain live, the hook log, the firewall rule).

## Consequences

Good: code the agent wrote can no longer read the person's files or workspace. It uses boundaries that Windows
enforces, with no second operating system.

Bad: a second account to keep (permissions, sign-in, toolchain). Still exposed: the agent's own Claude credential,
files and machine environment variables that every user can read, allowed network hosts, loopback services, and
the hook log that the agent can write. The layer does not limit the network by itself.

## Alternatives considered

- WSL2 with bubblewrap: a second environment and a Linux build of the hook; paths and tests differ.
- Docker Desktop: image upkeep, a Linux build of the hook, licence terms, slower cold builds.
- Windows Sandbox: edition limit, tools installed every start, one instance at a time (not verified), which does not fit a pool.
- Claude Code's sandbox on native Windows: does not run there, so it offers no protection.
- Keeping the hook alone: it stays as the first layer, but it does not cover code the agent writes.
