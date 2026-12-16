---
title: The Inbox page (Waits for you, Answered by the master)
kind: feature
tags: [ui, inbox, questions, parked, pause, live]
status: current
updated: 2026-12-08
sources: [830, 573, 437]
roles: [implementer, reviewer]
---
# The Inbox page

Part 4 of the new look (#573, D-052), built on the shared base (`look-base.md`). Code: `js/inbox.js`, the
`Inbox (task 573` block in `app.css`. Tests: `InboxPageTests` (the page, in node), `InboxApiTests` (what is in the list),
`InboxAnsweredApiTests` (the answered group).

## What it shows

- A counts line ("Waits for you" in red, Parked, Open questions, Answered by the master today) and the live
  indicator (`liveIndicator`, every 10 s; it skips reads while the tab is hidden).
- "Waits for you", oldest first, from `GET /api/projects/{key}/inbox`:
  - the pool's own pause (kind `paused`): reason, when it starts again, "Sign in again" when `pause.accountProblem`
    (`signInButton` from `claudeaccount.js`), "Resume now", "Open pool";
  - parked tasks (D-069): one line of what is left (`leftover`: the reviewer's first request for a gate rejection, else the
    first line of the reason) and five endings, one click each: Retry with a note (`POST pool/parked/{n}/retry`, the note
    goes in as a comment and the task gets fresh retries), Close as done (`close-done`), Close (not needed)
    (`close-not-needed`), Take it myself (`take`: leaves the pool, label `person`) and Open in Pipeline. The pool master
    may Retry with a note and Close, with its reason in the decisions list; it never takes a task (`ParkedEndings`);
  - questions: the open one is expanded on `--q-bg` with an amber bar; the others are one line with "Answer".
- "Answered by the master", newest first, from `GET /api/projects/{key}/inbox/answered`: the pool master's decisions
  since local midnight that nobody undid (`InboxAnsweredAsync`). The first 20 show, the rest behind "Show all".
  Undo calls `POST pool/decisions/{id}/revert` after a confirm.

## Task signals (#830)

- Kind `signal`: one item per task that runs in the pool (in the pool list, open, not parked, not merged), its newest
  task signal of the last 24 hours (ADR 0054). They come from `GET /api/projects/{key}/inbox/signals`, not from
  `inbox`, so they are **not** counted in "Waits for you", the tab badge, `/counts`, the "Needs you" lists or
  `pool.maxWaitingForYou`. An item leaves by itself when its task stops running in the pool.
- The "Task signals" panel sits under "Waits for you", newest first, and is drawn only when there is an item; the
  counts line then has "Signals N". A row has a Warning or Problem chip, the title "Task #N: <words>"
  (`TaskSignalKinds.Words`), the age, "Open task", "Dismiss" and the first fact; all facts and evidence paths are in
  the tooltip.
- Dismiss posts `inbox/signals/{n}/dismiss` with the shown `{kind, head}`, without a confirm. That (task, kind, head)
  never comes back, nor do the task's signals as old as it; a newer one with another head or kind shows again.
- Dismissals are in the workspace database, table `inbox_signal_dismissals`, created by migration
  `032-inbox-signal-dismissals.sql` (and by `039-store-tables.sql` in a database that is already past 032). It is an
  ordinary numbered migration (ADR 0201); there are no `-- additive` scripts any more. Nothing is stored in the browser.
- Tests: `InboxSignalTests`, `TaskSignalInboxTests`.

## For you: tasks labelled person (#910)

- A task labelled `person` is work only a person can do (record a video, run timings, change a protected setting). The
  pool never takes one: `pool add` (CLI and `POST pool`) refuses it with a message and a group run skips it; a run that
  finds one in the queue drops it with a pool event, and runs no triage or implement for it.
- The Inbox lists the open ones once, in their own "For you" panel under "Waits for you", from
  `GET /api/projects/{key}/inbox/for-you` (`InboxForYouAsync`, kind `for-you`). They ask no question, are in no
  waiting count, and no triage runs on them.
- Tests: `InboxProcessImprovementTests`, `PoolRereadTests`, `BackendCommandTests`.

## The open question

- Only one question is open: the oldest, unless a person opened another with "Answer". It stays open across refreshes.
- A click on an option only selects it (`aria-pressed`); a second click clears it. "Add a note" shows the text field;
  the typed text is kept per task in `localStorage` (`readDraft` / `writeDraft` from `needs.js`).
- "Save answer" posts `tasks/{n}/answer-and-continue` with `answerText` (stored as "Option A: ..." although the page
  numbers the options 1, 2, 3). When another triage is running the server says so; the page then waits with
  `triageAndWait` and triages the task after it.
- Each option has an action set by triage (`optionActions`, D-069): `close`, `close-and-follow-up`, `retry` or `keep`. Save
  sends the picked option's number (`option`) with the text. For `close` and `close-and-follow-up` the server closes the task,
  removes it from the pool and starts no triage; the follow-up is a new task labelled `person` with the option's text.
  When the option names a related project (`optionProjects`, ADR 0099) that is in the project's `related` list, the follow-up is
  a task of that project instead, without the `person` label, with a line naming the original task.
  `keep` (and an option without an action) works as above.
- Rows are kept between refreshes and only redrawn when their data changed, so a refresh never takes the focus out of
  the note. The age ("4h 12m") is updated in place.

## A question asked again (D-069)

Triage gets the earlier answers on the task and applies a matching one instead of asking (`EarlierAnswers.Match`: the
same question, or an option the answer chose). If it still returns needs-human with a question answered in the last
7 days, the card (`askedAgain` on the question) shows "Asked again after your answer at <time>", the earlier answer and
three buttons: Close task (`POST tasks/{n}/close`, which also takes the task out of the pool), Back to the pool with a
note (the note is saved as the answer and triage runs again) and Edit the task (a link to the task). It is not a new
item. Tests: `AnsweredQuestionTests` (fake triage), `InboxPageTests`.

## Rules kept from before

An answered question leaves the Inbox (in or outside the pool); a question of a task that waits for an open task is not
shown; a parked task whose question was answered leaves; a closed task drops its parked entry; a pause a person set is
not in the Inbox. These live on the server (`TaskOperations.InboxAsync`).

## Phone width

Below 1000px the two panels stack; below 640px a row wraps (chip and id, then the title, then age and actions) and the
Save button takes the full width.
