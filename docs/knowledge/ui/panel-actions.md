---
title: Panel actions (Task, Pipeline and group panels): one next-step bar
kind: convention
tags: [ui, design, buttons, actions, panel, task, pipeline, group]
status: current
updated: 2026-12-07
sources: ['D-087']
roles: [spec, research, implementer, reviewer]
---
# Panel actions: one next-step bar

How the actions of a task are laid out on the Task, Pipeline and System diff tabs of the shared panel, and the actions
of a group on the group panel of the Tasks page (D-087). The reference drawing of the task panel is
`docs/design/button-design/task-pipeline.html`; it supersedes `docs/design/panel-actions-mockup.html`.
The screens with only the buttons changed are one file per page: `docs/design/button-design/page-task.html`, `page-pipeline.html`, `page-diff.html` (hub: `index.html`).
The site-wide rule for links, buttons and labels is [actions.md](actions.md).

Pipeline steps, sub-steps and status pills are not part of this and do not change.

## The rules of the panel

A panel does not show every action at once. It shows where the task is and the one thing to do next.

1. **One next-step bar, under the title, the same on all three tabs.** The task has one next step whatever tab you
   look at. The bar says where the task is and puts the step at its right end.
2. **At most one blue button in the whole panel.** When the step needs input (a question, line comments, the merge
   decision), the form opens attached under the bar and the blue button is in the form; the bar itself then has none.
3. **At most one outlined button: the real alternative** (Implement now next to Add to the pool). Links go to places:
   Draft PR ↗, Open log, Gate report ↓.
4. **⋯ holds every other action that is valid now**, in flow order, Close task last in red. An action that does not fit
   the state is not in the menu at all, it is not greyed out.
5. **When the step is to wait, the bar says "nothing to press"**, and when it will move on by itself, and where you get
   told if it needs you.
6. **The head has only ✎ (edit), ↗ (new tab) and ✕ (close the panel).** No "Triage again" or "Edit task" in the head;
   they go to ⋯ and to ✎.
7. **Sections below the bar lose their action buttons:** Stop, I merged it / I rejected it, Implement now, Retry and
   the "Next" row move into the bar. What stays there acts on that section only: Open log, Attempt N folding, "+" on a
   diff line, Add comment.
8. **One word per action, everywhere** (the names below). A button that can do nothing in this state is not shown.

Buttons are the `.bt` system (`buttons.js`, `app.css`): blue `.bt.p`, outlined `.bt`, quiet `.bt.q`, danger `.bt.dz`
(red outline, never filled), icon-only `.bt.i` with a title. No `class: 'link'` buttons for actions.

## The top of the open task and the Details window (task 1421)

Under the tab strip the panel has, on all three tabs, the same top:

1. **The head** (`.rp-head.pdetail-head`): the task title, the largest text of the panel (24 px), and ✎. It has no task
   number any more; the only button in it is "Edit the task".
2. **One line** (`.pdetail-line`, wraps at 375 px, never scrolls sideways): `#id`, the triage state as a pill, the risk
   ("low risk"), "group #n" (the parent, when there is one), "after #n" for each depends-on, "updated <time>" and the
   link **Details**. Group and update time come from the Task tab's read of the task, so they show once it has loaded.
3. **The next-step bar** as before, with the open question and its answer form inside it.

**Details** opens a modal `<dialog>` (the `.pool-dlg` classes, so its body scrolls inside the fixed window, no new inner
scroll container) with what used to stand on the page: the branch, budget and agent runs, active time, events and last
activity (the server's meta line), then the triage reason, state, labels, parent, depends on, created and updated, the
models with the link to the project settings, and the history. Escape, ✕ and a click outside close it, and the focus
returns to the Details link. A redraw of the panel gives the open window
the new facts; another task or another address (Back too) closes it. A group without facts has no Details link.
While closed, the dialog stays in the panel's DOM, so these elements (`.tfacts`,
`modelPanel`, the history, the branch span) are still there.

Code: `detailPanel` in `pipeline.js` draws the line and the dialog; `renderDetail` in `tasks.js` fills the slots
(`detailSlots`, `detailsDialog`, `openDetails` in `taskdetails.js`). The window moves to the body while open, so a redraw of the
panel behind it does not close it. The Pipeline page reads the Task tab on every tab of an open task (not for a closed
one) so that Details has its facts.

## Owner decisions (7 Dec 2026)

1. **Ready, not in the pool:** Add to the pool is the blue step, Implement now is the outlined alternative.
2. **Verify:** Works on dev sets the label `verified:dev`, Works on prod sets `verified:prod`, the same labels a person
   adds by hand. No new state.
3. **Question card:** it sits in the bar on both the Task and the Pipeline tab.

Built (task 786): `editButton` in `pipeline.js` is the pencil (`.bt.i`, `data-action="edit-task"`); the head one
(`data-part="head-edit"`) opens the Task tab from another tab, or presses the Description one
(`data-part="description-edit"`) on the Task tab. Open in a new tab is `a.bt.i` next to the close `button.bt.i`. The
buttons of the panels and of the files they draw (`tasks.js`, `pipeline.js`, `taskedit-*.js`, `acceptance.js`,
`linecomments.js`, `logviewer.js`, `modelpanel.js`, `taskcomments.js`, `taskquestions.js`) use no old class;
`PanelButtonSystemTests` renders both panels and fails on one, and `OldButtonClassGuardTests` keeps the files off its
allowlist. A needs-a-person state has no Edit button in the bar: the pencil is the way in.

## The bar per state

The 21 states, from `nextState`, `StatusOf` and `ActionDue`. Dot: amber waits for you, blue an agent works, violet
waits for the pool or another person, red failed, green done, grey not started. Text in `{braces}` and the numbers,
times and dates come from the task. "Quiet" and "link" say how a control that is neither blue nor outlined looks.
⋯ items are listed in the menu order below; "none" means the bar has no ⋯.

### Qualify

| State | Dot | Sentence and muted line | Blue | Outlined, quiet, links | ⋯ |
|---|---|---|---|---|---|
| 1. Not triaged | grey | **Not triaged yet.** Triage reads the task and decides whether an agent can do it alone. About 2 minutes. | Triage | | Add to the pool (triage runs there first) · Implement now without triage · Close task |
| 2. Triaging | blue | **Triaging · since {time} · nothing to press.** The bar changes when triage has decided. | | | none |
| 3. Triage failed | amber | **Triage failed: {reason}.** Nothing in the task changed. Try again; if it fails twice, read the log. | Triage again | link Open log | Implement now without triage · Close task |
| 4. A question for you (needs-human, question open) | amber | **The agent asks you one thing before it can go on.** Pick an answer. With "Save and continue" the task goes back to triage and on by itself. | Save and continue (in the form) | form: quiet Only save the answer, link Change the task text instead ✎ | Triage again · Close task |
| 5. Answered, not triaged again | amber | **You answered · triage again to go on.** Your answer: "{answer}". Triage reads it and decides the next step. | Triage again | quiet Change the answer | Close task |
| 6. Triage out of date (`tr.stale`) | amber | **The triage rules changed after triage** (or the text). Triage again before an agent takes it. By the old rules it is {verdict}. | Triage again | | Add to the pool anyway · Implement now anyway · Close task |

The question form is attached under the bar: the question, the options with the recommended one marked, and the two
buttons. The two buttons replace the checkbox "after an answer, triage again".

### Queue

| State | Dot | Sentence and muted line | Blue | Outlined, quiet, links | ⋯ |
|---|---|---|---|---|---|
| 7. Ready, not in the pool | grey | **Ready for an agent · not in the pool.** The pool runs it with the others: {n} queued, about {time}. "Implement now" runs it alone, right now. | Add to the pool | Implement now | Triage again · Close task |
| 8. Queued, pool runs | violet | **In the pool queue · {place} of {n} · nothing to press.** An agent takes it in about {time}. You get a notice in the Inbox if it needs you. | | | Triage again · Remove from the pool · Implement now (skips the queue) · Close task |
| 9. Queued, pool paused | amber | **In the pool, but the pool is paused.** Paused by {who} at {time}. Nothing runs until the pool runs again. | Run pool (opens the Pool page confirm) | | Remove from the pool · Implement now · Close task |

### Implement

| State | Dot | Sentence and muted line | Blue | Outlined, quiet, links | ⋯ |
|---|---|---|---|---|---|
| 10. Running (a job or a pool slot) | blue | **Running: {step}, attempt {n} · since {time} · nothing to press.** {What the earlier attempts did}. You get a notice in the Inbox if it needs you. | | link Live log, danger Stop | none |
| 11. Paused: usage limit | amber | **Paused until {time} · usage limit · nothing to press.** It goes on by itself where it stopped. | | danger Stop | none |
| 12. Failed (run failed or gate rejected) | red | **Failed: the gate rejected attempt {n}.** {What failed}. Read the gate report, then retry, or send it back with line comments on the System diff. | Retry | link Gate report ↓ | Triage again · Remove from the pool · Send back with comments (opens System diff) · Close task |
| 13. Parked | amber | **Parked: the pool stopped after {n} attempts.** Retry puts it back in the queue; the agent starts from where it stopped. | Retry (the Pool page's retry of a parked task) | link Why ↓ | Triage again · Remove from the pool · Close task |

Stop asks first and works for a pool slot as well as a job. While the task runs there is no ⋯ and no ✎.

### Merge

| State | Dot | Sentence and muted line | Blue | Outlined, quiet, links | ⋯ |
|---|---|---|---|---|---|
| 14. Draft PR waits for you | amber | **Draft PR !{n} waits for your review.** Read the change on System diff. Merge the PR on GitHub, then say so here. A comment on a line sends it back instead. | I merged it | link Draft PR ↗, outlined Review the change (opens System diff, hidden when you are on it) | I rejected it · Close task |
| 15. Line comments written, not sent | amber | **{n} line comments not sent.** They go to the agent as one rework round. The PR waits until it is done. | Start rework | quiet Discard | none |
| 16. Waits to merge into the pool branch | violet | **Waiting to merge into the pool branch · nothing to press.** Gate passed after {n} fix round. The pool merges it. | | | Remove from the pool · Implement again |
| 17. Merged into the pool branch | violet | **In the integration branch · nothing to press.** A person merges the final PR; then the task goes to Verify dev. | | link Final PR ↗ | none |
| 18. You rejected the draft | amber | **You rejected the draft on {date}.** Close the task, or implement it again; write in the task what to change first. | Close task | Implement again | Triage again · I merged it after all |

Rule 2 names line comments and the merge decision as steps with a form. The drawing gives neither one: in states 14 and
15 the blue button is on the bar, and only the question (state 4) has a form.

State 15 replaces the bar of the task's state on every tab while comments are pending, so they are not forgotten.

### Verify

| State | Dot | Sentence and muted line | Blue | Outlined, quiet, links | ⋯ |
|---|---|---|---|---|---|
| 19. Check on dev (`ActionDue` "Verify dev") | amber | **Merged · check it on dev.** Try the acceptance tests on dev. "Found a problem" makes a follow-up task linked to this one. | Works on dev | link Acceptance tests ↓, outlined Found a problem | none |

Verify prod is the same bar for prod, with Works on prod.

### End

| State | Dot | Sentence and muted line | Blue | Outlined, quiet, links | ⋯ |
|---|---|---|---|---|---|
| 20. Done (verified on prod) | green | **Done · verified on prod on {date}.** Merged in PR !{n}. | | link PR ↗, quiet Reopen | none |
| 21. Closed without doing | grey | **Closed by {who} on {date}.** Nothing runs on a closed task. | | outlined Reopen | none |

## The ⋯ menu

One order everywhere, and each state shows only its own items:

1. Triage again
2. Add to the pool, or Remove from the pool
3. Implement now, Retry or Implement again
4. Send back with comments
5. I merged it, I rejected it
6. divider, Change the answer
7. divider, **Close task**

- The blue and the outlined step of the bar are never repeated in ⋯.
- An item has a short grey hint when its effect is not obvious ("skips the queue", "run alone").
- Close task is the only red item and is always last. It has Undo instead of "Are you sure?".
- Stop is not in ⋯: it is on the bar while something runs.

## Names

| Action | Name | Endpoint |
|---|---|---|
| Triage | **Triage** the first time, **Triage again** after | `POST /tasks/{id}/triage` |
| Run alone | **Implement now**; **Retry** after a failure; **Implement again** after a draft | `POST /tasks/{id}/start` |
| Queue | **Add to the pool** / **Remove from the pool** | `POST /pool`, `DELETE /pool/{id}` |
| Answer | **Save and continue**, **Only save the answer**, **Change the answer** | `/answer-and-continue`, `/answer` |
| Merge decision | **I merged it**, **I rejected it**, only when a draft waits | `POST /runs/{id}/decision` |
| Stop | **Stop**, on the bar, jobs and pool slots | `POST /jobs/{id}/stop` |
| Edit | **✎** by the title | |
| Close | **✕** closes the panel; **Close task** in ⋯; **Reopen** | `/close`, `/reopen` |

These replace the older names Start, Queue and Re-triage.

## Code

`js/nextbar.js`: `barModel(next, item)` is the pure state-to-bar table, `nextBar(key, item, next, ctx)` draws it.
`detailPanel` in `pipeline.js` calls it once under the title and meta line, outside the tab content, with the `next`
from `nextState` (states: not-triaged, triaging, agent-ready, stale, needs-human, pool-stopped, queued, running, merged,
closed). Merged is the card status pill "Merged". Stop of a job goes through `stop()` (confirm); a pool slot pauses the
pool now. Tests: `NextBarTests`.

## The group panel

- The bar says the group's progress: "2 of 4 ready · 1 merged · 1 waits on you", with a thin bar of the same parts
  (merged violet, ready green, waits amber).
- Primary: "Run N ready", today's Run pool for this group with the count of tasks it would run.
- ⋯: New sub-group, Move group….
- Adding a task is the last row of the group's task list: "+ Add a task to this group". Each row shows its state on
  the right (merged, ready, waits on you).

Built (task 787; since #860 the group panel has no Run button of its own and "Run pool for this group…" is an item of its ⋯, so the label "Run N open" is not drawn now, the run summary still counts open leaves): the run reads "Run N open", not "Run N ready" (decided by the pool master). N is the group run's own
selection, every open leaf at any depth, from one helper (`GroupSelection.OpenLeaves` in `Operations.cs`) that
`PoolOperations.RunGroup`, the run summary and the task tree all use. The tree's group `counts` also carry `ready`
(open, agent-ready, no job running) and `open`; `done` is the merged count. A leaf node has `ready` too, for the row state.

## Names

Short verbs: Start, Queue (tooltip "Add to the pool queue"), Implement, Edit, Re-triage, Close task, Reopen,
Run pool, Stop. The same action has the same name on every panel ("Add to the pool" is gone).
