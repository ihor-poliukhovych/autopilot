# 0297. The card of a skipped issue shows its text, follows GitHub, and Import reads the issue live

## Status

accepted

## Date

2026-12-28

## Context

ADR 0279 gives an open GitHub issue without a configured label one Inbox card with Import and Ignore. The card showed only the
number and title, so a person had to open GitHub to decide, a card stayed after its issue was closed or labelled, and Import used
the text stored when the card was first made (issue #986).

## Decision

This extends ADR 0279; nothing in it is replaced.

- **Details.** The card carries the issue's link, its author and whether the author is a bot (`issueUrl`, `issueAuthor`,
  `issueAuthorIsBot`), and `issueExcerpt`: the start of the issue text as plain text, cleaned like an import (`IssueText`), cut at
  600 characters with a marker. The page draws it as text, never as HTML. The link is a plain https `github.com` link or none, and
  opens in a new tab.
- **Removal and return.** Each intake run syncs the cards with the open unlabelled issues it read (`SkippedIssueStore.Sync`). A
  waiting card whose issue is not among them (closed, or labelled and imported) gets the state `closed` and leaves the Inbox. A
  `closed` card whose issue is open and unlabelled again shows again. An ignored or imported issue never shows again. A waiting
  card shows the issue's current title and text. No schema change: `closed` is a new value of the existing `state` column.
- **Safe reads.** A failed read (`IntakeReadException`, an answer that cannot be read) removes and changes no card. When the reader
  stopped at its limit (`UnlabelledRead.Complete` is false: 100 items) no card is removed for being missing.
- **Import reads live.** Import reads the issue's title, text and labels from GitHub (`IGitHubIssueReader.GetIssueAsync`) and makes the
  task from them. When GitHub cannot be read it uses the stored text, and the answer (`usedStoredText`) and the toast say so.
- An issue without a configured label still becomes a task only by the Import click; no run imports it.

## Consequences

Good: a person decides from the card; stale cards go by themselves; the task has the text the issue has at the click.

Bad: Import makes one more GitHub call and can be slower or fall back to the stored text; a run that read a full page of issues
cannot close cards.

## Alternatives considered

- Fetch the text only when the card is opened: one call per view, and nothing to show offline.
- Delete the row of a closed issue: a reopened issue would then lose the memory that a person ignored it.
