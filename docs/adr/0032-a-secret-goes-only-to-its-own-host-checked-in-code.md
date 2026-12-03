# 0032. A secret goes only to its own host, checked in code

## Status

accepted

## Date

2026-12-03

## Context

Task 28. Nothing in code stopped a token from being sent to another host: a URL taken from a setting, a parameter, or
a redirect answer could carry a secret away. A person listed each secret with the hosts it may reach (answer on the
task) and confirmed that the checks may be built from that list. The same record is D-077 in `DECISIONS.md`.

## Decision

`OutboundHostGuard` (`src/Autopilot.Core/Net`) is the one check. Before a request that carries a secret is built, the
host of its address is compared with the allowed host: only https (plain http only for a loopback host), exact host
match. On a mismatch the request is refused and nothing is sent. A redirect is never followed: the clients that send
a secret are built with automatic redirects off, and a 3xx answer is an error, so the secret is not sent again.

The allowed hosts: the Azure DevOps token and the git extra header go only to the host of `organizationUrl`; the service
principal client secret goes only to `login.microsoftonline.com` (sovereign clouds are not allowed, and the list is not
configurable); the GitHub token goes only to `api.github.com` or the host of the `HttpClient` base address; the
notification webhook address goes only to its own configured host. The table is `docs/SECRETS.md`. If the code ever
sends a secret to a host that is not in that table, it is a defect to report, not a host to add to the list.

## Consequences

Good: a wrong or tampered address cannot take a secret out; each secret has a refusal test (another host refused with no
request sent, redirect not followed).

Bad: a new secret or host needs a code change and a row in the table. The GitHub connector takes its `HttpClient` from the
caller, so the caller must build it with `OutboundHostGuard.NoRedirectHandler()`; the connector cannot check that itself.
No code builds the connector yet.

## Alternatives considered

A configurable allowed-host list per cloud: rejected for now, it widens what a setting can send a secret to.
A host check only at the HTTP handler level: rejected, the target would be known only after the request exists.
