---
title: How knowledge entries reach a role's prompt, and the keeper prompt version
kind: feature
tags: [knowledge, prompts, keeper]
summary: Why an entry shows only as one index line in an agent's prompt, and why keeper acceptance stats split by version
sources: [740, 742]
updated: 2026-12-05
---

# How knowledge entries reach a role's prompt

`KbPromptSection.Render` puts the entries chosen for a role in full, up to the token budget. Every other entry the
role may see (`KbContextAssembler.IsVisibleTo`), except skills and ADRs (they have their own one-line lists), gets one
line under "## Knowledge index": `- {title}: {summary} ({path})`, and the agent loads it with `kb_read` (task 740).
This replaced the old "left out at the size limit" path list, so an entry cut by the budget is still named.

- The summary is the optional front matter field `summary:`; without it the first non-heading body line is used. For
  most entries that line is a sentence of the body, not what the entry answers, so the agent may never open it. Give
  every entry a one-line `summary:` that names the symptom or question it answers. The knowledge keeper is asked to
  do this for every new entry.
- An entry with `roles: [...]` is left out of the index of the other roles too, not only out of the full section.

# The keeper prompt version (task 742)

Each proposal the `ClaudeKnowledgeKeeper` makes stores `keeperPromptVersion`: the first 12 hex characters of the
SHA-256 of its `SystemPrompt` plus `Schema`. `autopilot kb keeper-stats` prints accepted, rejected, pending and the
rate accepted / (accepted + rejected), "-" when both are 0, per version.

- Any edit of the keeper prompt or schema, even one character, starts a new version with no history. Compare
  versions only after each has enough decided proposals.
- Proposals made by a person, and proposals stored before this change, have an empty version and form their own row.
- `KbProposalStore` adds the column itself when it opens an older database (no numbered migration); old rows read
  back with an empty version.
