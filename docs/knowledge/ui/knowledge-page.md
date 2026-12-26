---
title: The Knowledge page (proposals queue, list, reader)
kind: feature
tags: [ui, knowledge, proposals, page, design]
status: current
updated: 2026-12-08
sources: ['D-092', 760, 761, 832]
roles: [spec, implementer, reviewer]
---
# The Knowledge page

The page of `docs/knowledge` and the decision records (D-092). Drawing: `docs/design/knowledge-page-mockup.html`.
Code: `wwwroot/js/knowledge.js` (the page), `knowledge-proposals.js`, `knowledge-tree.js`, `knowledge-reader.js`,
`knowledge-editor.js`, `knowledge-search.js`, `knowledge-analysis.js`; the decision records: `decisions-panel.js`, `decisions-model.js`; styles in the "Knowledge page" block of `app.css`.

## The Knowledge folder group (`kb.folder`, ADR 0274)

When a project sets `kb.folder` (Settings, Context and skills), the tree gets a group `folder`, "Knowledge folder", after
Workspace and before the kind groups. It is drawn whenever `tree.folder` is present, even with no entries or a warning, and
never without the setting. Its info block (`data-part=kb-folder-info`) shows the path, the content hash and the warning
(`kb-folder-warning`). Rows keep the folder tree; an empty file shows its file name with an "empty" tag, an empty subfolder
has an "empty" tag and no caret. Entries open at `#/p/<key>/knowledge/folder%2F<rel>` with the Edit pencil disabled
("Autopilot only reads this folder") and no Delete. An empty file's reader shows an "empty" badge and a next-step bar. The
bar's entry count does not include folder entries; the group's own count is the number of files. Code: `KnowledgeFolderPages.cs`,
`FolderKnowledge.cs`. The folder is read on every request, never from the 30-second cache.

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

## Decisions (task 832)

The records of `docs/adr` (files `NNNN-title.md`) are the **Decisions** group of the tree. There is no Decisions tab.
- The group row has **New decision** (`.bt`, outlined) at its end. The group is always drawn once the project has entries,
  so the first record can be made. The row of each record carries its status chip (`accepted`, `proposed`,
  `superseded by NNNN`); a record that waits in the pull request gets the usual blue dot.
- While the group is open, a chip row under it filters by status (All, Accepted, Proposed, Superseded, Other). It is hidden
  with the group.
- Picking a record opens its reader on the right: number and title once, the status chip, "Pending in PR #n" when it waits,
  the path, **Edit**, **Supersede** and **Delete**, the missing-sections warning, the rendered text with links to other
  records, and the links both ways. Edit checks the five headings while typing and saves with the loaded version; New asks
  for a title and opens the new record in the editor; Supersede asks which record replaces it; Delete asks first.
  They all call the `/projects/{key}/decisions` endpoints (unchanged) and end in the same toast as an entry:
  "Pending in PR #n" (or "Not committed" without a remote).
- Addresses: a record is `#/p/<key>/knowledge/docs%2Fadr%2FNNNN-title.md`. The old `#/p/<key>/decisions` and
  `#/p/<key>/decisions/<file>` redirect to `#/p/<key>/knowledge/decisions` (group open) and to the record. Only ADR files
  are in the group; the D-NNN entries of `DECISIONS.md` are not.
- `docs/adr/README.md` and `template.md` are plain read-only entries of the group.
- The old page's box of "Not committed" files is gone: the bar's pending list and the toast say what waits.

## The reader

Kind chip and tags, the title with Edit (pencil `.bt.i`, disabled for files outside `docs/knowledge`; decision records have their own reader, below) and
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
