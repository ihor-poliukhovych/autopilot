---
title: Line comments on a diff and the rework run
kind: feature
tags: [ui, diff, comments, rework, azure-devops, pull-request]
status: current
updated: 2027-01-02
sources: [213]
roles: [implementer, reviewer]
---
# Line comments on a diff and the rework run

Task 213 (D-081, ADR 0035). The app draws the change itself (`js/linecomments.js`), because the explainer
frame is sandboxed and cannot host an editor. Styles: the `#213` block (`lc-` classes) in `app.css`.

## The System diff tab draws one change (task 1423)

The tab no longer prints raw git text and no longer has a second "Changed lines" section. `GET /runs/<id>/diff?scope=`
returns, next to the scopes and the raw text, `files`: the same diff parsed by `UnifiedDiffParser` (`ScopedDiff.Files`),
for every scope (Whole branch, Red Test, Implement/Fix, Self-review). `rawDiff` in `pipeline.js` draws `files` with
`changedLines(key, run, { layout: 'change', data, canComment })`; the list of files and the boxes are `changeView` in
`js/diffchange.js`:

- **Left**: the list of files grouped by folder with `+added −removed`; a click opens the file's box (if folded),
  scrolls to it and focuses its head. At 640 px and below the list is a fold ("Files (N)") above the change, and a tap on
  a file closes it.
- **Right**: one box per file that folds (the head is a button, `aria-expanded`), with its path and counts and the marks
  `new`, `deleted`, `renamed`, `test`. Files of tests start folded. The fold choice survives a redraw. The head says how
  many comments the box holds, so a folded box does not hide them. A long line wraps. Without a mouse a
  tap on a line opens its comment, unless text is being selected or an editor is open. An editor with unsaved text is
  never replaced by another one: it takes the focus. Another scope does not replace it either: see "Unsaved text" below. Boxes are kept by path and occurrence:
  a step that changed a file in two commits has two entries for it.
- **Files without lines**: the marks come from git's header lines (`new file mode`, `deleted file mode`, `old mode`,
  `new mode`, `Binary files`), not from the hunk header. The box has a one-line note: binary, mode change, rename without a
  content change, new or deleted empty file.
- **Lines**: old number, new number, a `+` / `−` sign and the added/removed colour; the sign stays, so colour is not the
  only mark.
- **Top bar**: how many comments are not sent yet, "Mirrored to PR !n" or "Local only", and "Start rework" (the confirm
  dialog below). That button is not a primary one: the next-step bar has the only primary. Under the bar: a notice when
  comments are not mirrored, and a hint while there are no comments.
- **Comments** stand under their line and can be added, edited, deleted and sent as before. They are anchored to lines of
  the whole branch, so the other scopes draw no "+" and no comments and say so.
- **Comments on lines not shown**: a comment that is not sent yet and whose line is no longer in the diff is listed above the
  change with the same edit, delete and "Send again", so every comment the top bar counts is on the page. A comment that went
  into an earlier rework run is not listed when its line is gone.
- **Size limit**: above `RunOperations.MaxDiffChars` the answer has only the complete files that fit, and `omittedFiles` is
  the number left out. A step scope draws these files and the note under the change says how many are left out; when not one
  file fits, the cut raw text is shown. The whole branch is drawn from `diff-lines` instead, which has no limit, so every
  line can be commented.
- **When the read by scope fails** for the whole branch (the run has no base commit, or it no longer exists), the tab draws the
  same change from `diff-lines`, which falls back to the base branch. It does the same when the whole branch has no files: that
  read tells "no changes" from a branch that is gone. When `diff-lines` fails too, the tab shows the reason, "Try again" and the
  comments in the list above.
- Otherwise the raw text is shown only when the answer has no parsed files or the drawing module cannot load. The old
  "Changed lines" drawing (`changedLines(key, run)` without options) stays for its own tests and is not used by the tab.
- **Unsaved text**: whoever replaces the drawn change asks it first (`root.keepsUnsaved(then)` in `linecomments.js`). With
  unsaved text the editor is shown and takes the focus, and a toast says to save or cancel first. A scope button asks at the
  click and again when the answer has arrived, because text can be typed in between; then the old change and the pressed
  button stay. Text of spaces only does not count.
- Tests: `LineCommentSectionTests` (the scenarios from `change` on), `DiffScopesTests`.

## A very big change and unchanged lines (task 1424)

- **Very big change.** With more than 100 files or 5,000 changed lines (`DiffScopes.MaxFiles`, `MaxChangedLines`) the answer of
  `GET /runs/<id>/diff` has `large: true`, the files with counts and marks (`folded: true`, no `hunks`) and an empty `diff`. The tab
  folds the files into folders (two path levels) with counts, a "Find a file by name" field, and loads a file when it is opened:
  `GET /runs/<id>/diff-file?scope=&path=&occurrence=` returns that file parsed. A binary file, or one over 2,000 changed lines
  or 1 MB of text in its changed parts (`MaxFileLines`, `MaxFileBytes`, `tooBig`), says so in place of its lines and is not loaded.
  The limit of 2,000 changed lines is fixed and on purpose: such a file is read in the branch, and its lines cannot be commented here.
  An opened file is filled once, and a folded folder or a file the field does not find is only `hidden`, so unsaved text stays.
  Folders and files say "N comments"; a comment whose file is not loaded is in "Comments on lines not shown" until the file is opened.
- **Unchanged lines.** The whole-branch scope draws a row "Show N unchanged lines" before the first, between and after the last
  hunk (`gapsOf` in `diffchange.js`; the length of the file comes from `newLineCount`). `GET /runs/<id>/diff-context?path=&first=&last=`
  reads them from the head commit of the run's branch through git (`GitClient.ReadBlobsAtAsync`), at most 500 lines per answer; a
  binary file or one over 1 MB answers with `kind` `binary` or `toobig` and no lines. More lines of a gap are added to the rows that
  are there. A change drawn from `diff-lines` has no row after the last hunk, because that read does not give the length of a file.
  When `diff-lines` is the fallback for a run with no readable base commit, no unchanged lines are offered: their read needs that commit.
  Nor are they when `/diff` answers without `head`, which means there is no local branch: `diff-lines` also takes a remote one,
  `diff-context` does not. An empty `files` does not mean that: it is empty too when the first file alone is over the size limit.
- **An editor moves to its line** when the lines of a comment from "Comments on lines not shown" arrive. If the file box, file or
  folder was closed meanwhile, it opens (`draw.reveal`). An editor that was there already, in the view a redraw replaces, stays
  folded away (`big.had`), and the find field keeps its text. Text a person typed in the field after opening the file also stays
  when the lines arrive: the file opens but may stay hidden by the field.
- **The branch moves while the tab is open.** `/diff` and `diff-lines` return `head`, the commit that was read. The page sends it as
  `&head=` with `diff-file` and `diff-context`. The server only compares it with the commit the branch is at, and answers 409 when
  they differ. The page shows that text with "Reload the change"; while a comment has unsaved text it gives that text the focus and says so in a toast instead.
- **Refused paths.** Both endpoints refuse a path that is not a file of the change (including `..`, an absolute path or a drive
  letter in front; a colon elsewhere in a name is allowed) with 400 or 404 and no content.

## Parts

- **Diff lines**: `GET /api/projects/<key>/runs/<id>/diff-lines` (`DiffLineOperations.DiffLinesAsync`, parser
  `UnifiedDiffParser`): files, then hunks, then lines with old and new number and kind. Compared with the
  run's base commit (`base.txt`, moved on when the base is merged in before the gate), else the base branch. Unknown run: 404. A branch that
  cannot be read: 409 with the reason. The System diff tab uses it when the read by scope fails, has no files, or cuts the whole branch.
- **Comments**: `LineCommentStore` (`src/Autopilot.Core/Diff`), one `line-comments.json` in the project's data folder.
  `POST /runs/<id>/line-comments` saves (and mirrors), `PUT` and `DELETE /line-comments/<id>` edit and remove, both
  until the comment has a `reworkJobId` (then 409). `POST /line-comments/<id>/mirror` is "Send again".
- **State**: `GET /tasks/<id>/rework-state?runId=` gives the comments, whether comments are mirrored for this run
  (`mirror.enabled`, `mirror.pullRequestId`) and the active job of the task (`active`, `busy`). The section reads it
  again every 10 s and never rebuilds an open editor or dialog; a change that arrives meanwhile is applied when it closes.
  After a redraw the focus goes back to the control that had it.
- **Mirror** (Azure DevOps only): `ILineThreadMirror` (`UiBackend`) calls `IAzureDevOpsPullRequests.PostLineThreadAsync`.
  The thread carries a hidden marker with the comment id, so a second post finds it and posts nothing. Text is
  HTML-encoded. Edit is not re-posted, delete removes only the local copy.
- **Rework**: `POST /tasks/<id>/rework` with `{ confirm: true, commentIds }` writes `rework-instruction.md` in the
  run folder and starts `implement <id> --rework-file <file>` as a job. `AutopilotPipeline.ImplementAsync` then works on
  the task's existing branch (`GitClient.AddWorktreeOnBranchAsync`, no reset, no new branch) and the comment lines are
  the findings the implementer must fix. 400 without confirm data, 409 while a run of the task is active or when a listed
  comment is locked already. Without `--rework-file` an existing branch is still an error.

## UI rules

- The "+" in the first column of each line opens an inline editor (Ctrl or Cmd+Enter saves, Esc cancels, focus returns to
  the "+"). Removed lines are the old side, all others the new side.
- Card status: "On PR !n", "Not sent to PR" with the reason, "In rework #<job>" (read-only), or none for a local tracker.
- "Start rework" in the top bar is off with 0 comments or while a run of the task is active; the next-step bar offers the
  same action as its primary button while comments wait. The confirm dialog lists `file:line` and text, focus starts on Cancel, Esc closes it and the focus goes back
  to the button.
- Tests: `LineCommentApiTests`, `LineCommentMirrorTests`, `LineCommentReworkTests`, `LineCommentLifecycleTests`,
  `LineCommentSectionTests` (runs `tests/Autopilot.Web.Tests/js/linecomments-harness.mjs` in Node), `ReworkFileTests`.
