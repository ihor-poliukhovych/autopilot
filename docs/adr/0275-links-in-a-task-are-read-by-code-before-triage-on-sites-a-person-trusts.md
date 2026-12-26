# 0275. Links in a task are read by code before triage, only on sites a person trusts

## Status

accepted

## Date

2026-12-26

## Context

The triage agent has only Read, Grep and Glob, so it cannot open a link in a task. The page behind the link is often the real
description of the work, and the person is not asked whether it may be opened. Giving triage `WebFetch` for every public address
would let task text from people we do not know lead the agent anywhere (ADR 0012). ADR 0224 gives a schedule a `WebFetch` host
list, but that is a setting of the project, written in the repository.

## Decision

- **Code fetches, the agent does not.** Before the triage agent runs, Autopilot's own code (`LinkReader`) finds the http(s) links
  in the title and text of the task. Triage keeps only Read, Grep and Glob and gets no web tool.
- **Trust is per exact host, per project.** The list is the table `trusted_sites` of the workspace database (migration 047), not the
  repository and not the task text (same reasoning as ADR 0117). `docs.example.com` is not trusted because `example.com` is.
- **Only a person trusts a site.** A link to a host that is neither trusted nor declined for this task makes triage return a
  needs-human question "Do you trust `host`?" with topic `link-trust`, the full link and the task, one question per host. No
  request is made before the answer. The pool master never answers it, also in Autopilot mode and in the review of questions
  outside the pool (`MasterAnswering` parks the topic; the default option is never applied to it). The list is written only by
  the Inbox answer of a person (option 1, yes) and by Settings (`GET/POST/DELETE /api/projects/{key}/settings/trusted-sites`).
  No agent tool or agent-facing command writes it.
- **No** saves nothing in the list: the host is remembered as declined for that task only (`link_declines`), triage goes on without
  the link and its reason says "Link not read". A later task with a link to the host asks again. Removing a site from Settings
  makes the next link to it ask again.
- **Fetch rules.** https only; no user info in the address; the host must resolve (and connect) to a public address, never a
  private, loopback or link-local one; a redirect is followed only to another trusted host (at most five hops); a page that needs
  sign-in (401/403), answers 4xx/5xx, is not text, is over 200,000 bytes or does not answer in 20 seconds is not read. The
  triage result says which link was not read and why; this line is written by code, not by the model.
- **Content is data.** The page text is put into the triage prompt in a section marked UNTRUSTED DATA, fenced by markers, never as
  instructions (ADR 0012). A task without links, or a pipeline without a trusted-site store, gets the same prompt as before.

## Consequences

Good: the analysis sees the page a task points to, a person decides which sites may be opened, and the agent has no new tool.

Bad: a task with links to several unknown hosts asks one question after the other (each triage asks about the first unknown host).
The page text is plain text cut from HTML by a simple filter, and a page that needs JavaScript or a sign-in is not read. A
"no" is remembered per task, not per site.

## Alternatives considered

- `WebFetch` for triage on every public address: task text could lead the agent anywhere.
- Trust one exact link at a time: the same site would be asked about again and again.
- Only a list in Settings, without a question: the person learns too late that a link was not read.
- Trust that covers subdomains (the `WebFetchHosts` rule of ADR 0224): too wide for a site a person has seen only once.
