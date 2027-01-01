---
title: Line comments on a diff and the rework run
kind: feature
tags: [ui, diff, comments, rework, azure-devops, pull-request]
status: current
updated: 2026-12-03
sources: [213]
roles: [implementer, reviewer]
---
# Line comments on a diff and the rework run

Task 213 (D-081, ADR 0035). The System diff tab of the shared detail panel keeps the raw diff and the explainer frame,
and adds a "Changed lines" section under them. The app draws it itself (`js/linecomments.js`), because the explainer
frame is sandboxed and cannot host an editor. Styles: the `#213` block (`lc-` classes) in `app.css`.

## Parts

- **Diff lines**: `GET /api/projects/<key>/runs/<id>/diff-lines` (`DiffLineOperations.DiffLinesAsync`, parser
  `UnifiedDiffParser`): files, then hunks, then lines with old and new number and kind. Compared with the
  run's base commit (`base.txt`, moved on when the base is merged in before the gate), else the base branch. Unknown run: 404. A branch that
  cannot be read: 409 with the reason.
- **Comments**: `LineCommentStore` (`src/Autopilot.Core/Diff`), one `line-comments.json` in the project's data folder.
  `POST /runs/<id>/line-comments` saves (and mirrors), `PUT` and `DELETE /line-comments/<id>` edit and remove, both
  until the comment has a `reworkJobId` (then 409). `POST /line-comments/<id>/mirror` is "Send again".
- **State**: `GET /tasks/<id>/rework-state?runId=` gives the comments, whether comments are mirrored for this run
  (`mirror.enabled`, `mirror.pullRequestId`) and the active job of the task (`active`, `busy`). The section reads it
  again every 10 s and never rebuilds an open editor or dialog; a change that arrives meanwhile is applied when it closes.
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
- The rework bar shows the count, the mirror badge and "Start rework...", off with 0 comments or while a run of the task
  is active. The confirm dialog lists `file:line` and text, focus starts on Cancel, Esc closes it and the focus goes back
  to the button.
- Tests: `LineCommentApiTests`, `LineCommentMirrorTests`, `LineCommentReworkTests`, `LineCommentLifecycleTests`,
  `LineCommentSectionTests` (runs `tests/Autopilot.Web.Tests/js/linecomments-harness.mjs` in Node), `ReworkFileTests`.
