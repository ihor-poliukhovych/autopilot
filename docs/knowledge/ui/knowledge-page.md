---
title: The Knowledge page (proposals queue, list, reader)
kind: feature
tags: [ui, knowledge, proposals, page, design]
status: current
updated: 2026-12-05
sources: ['D-092', 760, 761]
roles: [spec, implementer, reviewer]
---
# The Knowledge page

The page of `docs/knowledge` and the decision records (D-092). Drawing: `docs/design/knowledge-page-mockup.html`.
Code: `wwwroot/js/knowledge.js` (the page), `knowledge-proposals.js`, `knowledge-tree.js`, `knowledge-reader.js`,
`knowledge-editor.js`, `knowledge-search.js`, `knowledge-analysis.js`; styles in the "Knowledge page" block of `app.css`.

## What it shows first

A person comes here to review what agents propose, find and read a rule, fix a stale one or see what is not merged yet.
Only the first waits on someone, so without a selected entry the right pane is the review queue of proposals.

## Layout

- **Bar** (`.bar.kb-bar`, above the columns): `57 entries`, `12 proposals wait for you` (amber, hidden at 0) and
  `2 changes pending in PR #175 ▾`, which opens the file list of the knowledge pull request (`pendingNote`). On the
  right: Analyze the repository… (`.bt.g`, asks with the cost first; hidden when the state is `not-available`; its
  progress line sits under the bar), Add skill (`.bt`), New entry (`.bt.p`, the one primary).
- **Left column** (340px): search, the `Proposals to review` row with its count (`kb-proposals-btn`, `aria-pressed`
  while the queue is shown), then the entries grouped by kind (System first). Rows show the whole title, no tags;
  a file that waits in the pull request gets a blue dot (`kb-pending-tag`, tooltip "Pending in PR #n"). While the search
  box holds text its results replace the row and the list.
- **Right pane**: the queue, the reader, or the editor.

## The proposals queue

One bar per proposal: dot, sentence, reason, `path · from #tasks · age · +added −removed` (or `n lines` for a new
entry), Reject (`.bt`) and Accept (`.bt.p`).

| Dot | Sentence | Buttons |
|---|---|---|
| blue | Change "entry title" (the title from the list) | Reject, Accept |
| green | New entry "title" (front matter title, else the first heading, else the path) | Reject, Accept |
| amber | Needs a rewrite: ... (the reason is the rewrite reason) | Reject |
| amber | Out of date: ... (`cannotApply` from GET /kb/proposals: the diff no longer fits the file) | Reject |

GET /kb/proposals checks each proposal against the files an accept writes to (the kb/updates branch while it holds
changes, else the project folder) with `KbProposalApplier.CannotApplyReason`, so a diff written against an older file
never shows Accept. Accept commits and pushes to the pull request and can take many seconds: the item shows a spinner
and "Saving to the pull request…" in place of its buttons, and every other Accept and Reject waits until it is done.

Only one is open; the first one at the start. An open bar shows its diff, at most 14 lines (`DIFF_PREVIEW`) with
"Show all n lines". After Accept or Reject the next one opens and the counts in the bar and the row follow. With
nothing waiting the pane says "Nothing waits for you".

## The reader

Kind chip and tags, the title with Edit (pencil `.bt.i`, disabled for decision records outside `docs/knowledge`) and
Delete (`.bt.dz`, asks with the entries that link to it), one line of facts (`status · updated · reviewed · in the
context of every task · for roles · from #tasks`), the path, then the text and the links both ways. Two states get a
next-step bar: a generated page ("Generated, read only" with Open <source>) and a file with a change in the pull
request ("A change waits: Pending in PR #n" with Open the pull request ↗). A plain entry has no bar.

Markdown tables render (`renderMarkdown` in `taskedit-editor.js`, shared with the task description): a row with pipes,
a separator row (`|---|:-:|`), body rows while lines hold a pipe; `\|` is a pipe inside a cell.

## Not on the page yet

Task 761 adds a marker for entries not reviewed for long.

## Changed this week

`GET /kb/tree` gives each entry its front matter `updated` (`yyyy-MM-dd`, null when missing, unparsable or a folder). The
list draws a "Changed this week" group (kind key `recent`) before System and the kind groups: entries updated today or in
the 6 days before (browser's local date), newest first, then title, path. A future or bad date is left out. No recent
entry, no group. The entries stay in their kind group too and the `N entries` count is unchanged. Each row ends with
`span.kb-date` (`today`, `yesterday`, else `Dec 4`; the tooltip is `Updated yyyy-MM-dd`). The group opens and closes like the
others and is remembered under `recent`. Code: `changedThisWeek` in `knowledge-tree.js`; test: scenario `recent` of `kb-harness.mjs`.

## Reads use a cached view

`GET /kb/tree` also returns `proposals` (the number of pending proposals) and `viewAt` (when git was read), so one request
draws the bar, the list and the count; the entry loads after it. Tree, entry, search, proposals and decisions reads share
one cached view per project (`KbUpdateFlow`): 30 seconds, dropped on every save, accept, reject, a change of the base branch
head and `GET /kb/tree?refresh=true`. Reads never ask the pull request host. Only the pending list's "Check the pull request
again" (the refresh) and saves do; a merged or closed pull request otherwise shows after a save or a check.

## Tests

`KnowledgePageTests` (Node harness `tests/Autopilot.Web.Tests/js/kb-harness.mjs`: scenarios `waiting`, `proposals`,
`pending`, `reader`, `system`, `phone`, `aria` and the rest), `TaskEditEditorTests` for the table renderer.
