# 0034. Knowledge has a size-capped quickstart and a generated fix index

## Status

proposed

## Date

2026-12-04

## Context

Tasks 714, 715 and 717. Every role's context is assembled from docs/knowledge, and entries grew into long notes
(for example `testing/why-tests-were-unstable.md`) that mix several symptoms and fixes. An agent pays for every
always-loaded line, and a fix hidden in the middle of a long entry is found neither by a person nor by search.
The knowledge keeper proposes entries one file at a time (`KbProposal` has one target path), and ADR 0014 says a
person runs `kb eval` by hand before a keeper prompt or schema change merges.

## Decision

- One always-loaded quickstart, `docs/knowledge/context/quickstart.md` (build and test commands, layout, key
  defaults), comes first in every role's context. The scanner reports an error when it is over a fixed size limit
  or when a second always-loaded quickstart exists; `kb check` fails on it.
- A fix is its own entry of kind `fix` (symptom, cause, fix, sources). `docs/knowledge/fixes/index.md` is generated
  from all fix entries, one line per fix, and is always given to triage, implementer and reviewer. Fix bodies reach
  an agent only through search.
- The keeper proposes only the fix entry. Accepting it rebuilds the index, so the index line arrives with the same
  proposal; the index is never edited by hand or by a proposal.
- The knowledge check warns about an entry over a size limit and about an entry with several symptom/fix sections
  but no fix-index line. These are warnings next to the existing front matter issues, shown on the Knowledge page
  and in the scan.
- The keeper prompt line "propose quickstart changes only as replacements, never as additions past the limit" and
  the keeper schema's `fix` kind are left to a person, who runs `kb eval` before they merge (ADR 0014).

## Consequences

Good: always-loaded context stays small and bounded; each fix can be found, listed once and reviewed alone; the
proposal format is unchanged.

Bad: the quickstart must be kept short by replacing lines, not adding them; until the keeper prompt follow-up
merges, the keeper may still propose quickstart additions that the check then rejects. The size limits and the
section and index-line rules are internal settings that may need tuning.

## Alternatives considered

- The keeper proposes the fix entry and the index line together: rejected, it widens the single-target proposal
  format and the index would no longer come only from the entries.
- The agent changes `ClaudeKnowledgeKeeper.SystemPrompt` in the same task: rejected, ADR 0014 requires a person's
  `kb eval` before a keeper prompt change merges.
- Several always-loaded entries or no size limit: rejected, the always-loaded context would grow without bound.
