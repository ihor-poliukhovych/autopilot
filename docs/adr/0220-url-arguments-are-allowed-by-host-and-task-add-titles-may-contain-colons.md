# 0220. URL arguments are allowed by host, and task add titles may contain colons

## Status

accepted

## Date

2026-12-18

## Context

The shell hook refuses every argument that contains `:`, so that an agent cannot name an absolute path such as
`C:\Windows\...`. A URL has a colon too, so an allowed command that takes a URL (`yt-dlp`, `curl`, `gh api`) could not
be used, and a task title in the project's own form `area: what changes` was refused by `autopilot task add`
(issue 716).

## Decision

- A new setting `allowedUrlHosts` (list, empty by default) names the hosts whose `http://` or `https://` URLs may be
  passed as arguments to an allowed command. It reaches the hook as `ToolPolicy.AllowedUrlHosts`, from the pipeline
  config and from the scheduled run.
- A URL is allowed only when its host equals a listed host, ignoring case. A URL with user info, a backslash, a host that
  only starts or ends with a listed one, or another scheme is refused. The deny reason names the host and the setting.
  A URL still passes the other argument checks (forbidden option prefixes, `..`).
- Why by host and not for every URL: a URL sends data to, or fetches from, a server. An allow-list of hosts keeps the
  agent to the servers a person named, in the same way as `OutboundHostGuard` does for secrets (ADR 0032).
- For `autopilot task add` a title word that ends in `:` (`area:`) is accepted. Any other colon, and every drive path
  (`C:\...`, `D:/...`), is still refused, and the `--project`, `--workspace` and fixed label checks still apply.
  Why: the conventional commit form is the project's own title convention, and a word ending in a colon cannot name a
  path.

## Consequences

- A project that wants `yt-dlp` on a channel lists `www.youtube.com` in `allowedUrlHosts`.
- The colon rule is unchanged for every other command and for the configured build and test lines.

## Alternatives considered

- Treat every http(s) URL as safe: refused, because an allowed command could then send data to any host.
- Allow colons in every argument: refused, because `C:\...` paths would pass.
