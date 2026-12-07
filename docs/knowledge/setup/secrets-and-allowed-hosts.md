---
title: Secrets and the hosts they may go to
kind: rule
tags: [security, secrets, redirects, azure-devops, github, webhook]
status: current
updated: 2026-12-03
sources: [28]
roles: [implementer, reviewer]
---
# Secrets and the hosts they may go to

Every secret has one allowed host, checked in code by `OutboundHostGuard` (`src/Autopilot.Core/Net`) before the
request is built. The full table (secret, where it is read, hosts, redirects) is `docs/SECRETS.md`; the decision is
ADR 0032 (D-077).

- Azure DevOps token and git extra header: only the host of `organizationUrl`.
- Service principal client secret: only `login.microsoftonline.com`.
- GitHub token: only `api.github.com`, or the host of the `HttpClient` base address.
- Notification webhook address: only its own configured host.

## Rules for code that sends a secret

- Call `OutboundHostGuard.EnsureAllowed(target, name, allowedHosts)` before the request exists; call
  `EnsureNotRedirected(response, name)` on the answer.
- Build the `HttpClient` with `OutboundHostGuard.NoRedirectHandler()`. A client that follows redirects resends the
  secret before the code sees the 3xx answer. Git runs with `http.followRedirects=false`.
- Add a refusal test for each new secret: another host is refused and no request is sent; a redirect to another host is
  not followed. Add the row to `docs/SECRETS.md`.
- Never widen an allowed host to make a test pass: change the test host. Never add a new host without a person's
  decision; a secret found going to a host that is not in the table is reported, not allowed.
