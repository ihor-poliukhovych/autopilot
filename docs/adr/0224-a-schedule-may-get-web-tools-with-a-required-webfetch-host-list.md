# 0224. A schedule may get web tools, with a required WebFetch host list

## Status

accepted

## Date

2026-12-18

## Context

Issue 720, task 1120. A scheduled run has a fixed tool list (Read, Grep, Glob, Bash, Write, Edit, Skill) plus picked MCP
servers. A weekly schedule that looks for new quarterly reports of companies listed outside the US needs to read public
pages, but could not get WebFetch or WebSearch. The policy already has safe rules for both (https only, no credentials,
default port, no private or local address), used by the research role. A scheduled run is different from research: it has
a shell and write access, so a name that resolves to a private address cannot be excluded by those rules alone.

## Decision

- A prompt schedule has optional web tools, set by a person with `schedule add --allow-tool WebFetch`,
  `--allow-tool WebSearch` and the repeatable `--web-host <host>`. They are stored with the
  schedule (in its existing JSON column, so the schema version does not change) and `schedule show` prints them.
- WebFetch needs at least one allowed host. A schedule with WebFetch and no host is refused with a message; so is a host
  without WebFetch, a host that is not a public DNS name (a scheme, path, port, single label, `.local`, `.internal`).
- A run with these options gets WebFetch and/or WebSearch in its allowed tools. A schedule without them gets what it got
  before, and a WebFetch call in its run is denied as a tool not on the list.
- In a run with WebFetch, an address must be on a listed host or on a subdomain of one, on top of the existing web rules.
  A private, loopback, link-local or local address is denied even when listed; so are http, credentials and a port other
  than 443.
- WebSearch has no host list. The research role has no list either, so its behaviour is unchanged.

## Consequences

Good: a schedule can read public pages on sites the person named, and nothing else on the web, without widening other
runs.

Bad: a run with web tools and a shell can still pass data to a listed host through the URL; the person who lists a host
trusts it. A listed name that resolves to a private address is not caught by the check, which sees only the name.
WebSearch is not limited by hosts.

## Alternatives considered

- Web tools without a host list: any public page, wider than the use needs.
- `curl` through `--allow-command`: arguments with `:` are refused, and it would bypass the web rules.
- A global switch for all schedules: gives the grant to schedules that do not need it.
