---
title: Panel actions (Task, Pipeline and group panels): one next-step bar
kind: convention
tags: [ui, design, buttons, actions, panel, task, pipeline, group]
status: current
updated: 2026-12-05
sources: ['D-087']
roles: [spec, research, implementer, reviewer]
---
# Panel actions: one next-step bar

How the actions of a task or a group are laid out on the Task, Pipeline and Diff tabs of the shared panel and on the
group panel of the Tasks page (D-087). The reference drawing is `docs/design/panel-actions-mockup.html`.
The site-wide rule for links, buttons and labels is [actions.md](actions.md).

## The rule

A panel does not show every action at once. It shows where the task is and the one thing to do next.

1. **One bar, one place.** Under the number and title, the same bar on every tab of the panel. It replaces the action
   row of the Task tab, the Edit task / Triage again buttons in the panel head and the Pipeline next-step banner.
2. **The bar follows the state.** A coloured dot, a bold sentence (where the task is) and a muted line (why or what
   next). Next to it one primary button, the next step. A second, secondary button only when there are two real
   choices (Start and Queue for a ready task). The state comes from `nextState` in `pipeline.js`.
3. **The rest goes under a ⋯ menu**, always in this order: Re-triage, Start now, Queue, then a divider and
   Close task / Reopen in red. A running task has no ⋯, only Stop.
4. **Edit sits where the text is**: a pencil icon button next to the title and on the Description section, never
   among the run actions.
5. **Buttons are the `.bt` system** (`buttons.js`, `app.css`): primary `.bt.p`, secondary `.bt`, danger `.bt.dz`
   (red outline, never filled), icon-only `.bt.i` with a title. No `class: 'link'` buttons for actions: a link only
   goes somewhere (Open in a new tab is an icon button ↗ next to ✕).

Built (task 786): `editButton` in `pipeline.js` is the pencil (`.bt.i`, `data-action="edit-task"`); the head one
(`data-part="head-edit"`) opens the Task tab from another tab, or presses the Description one
(`data-part="description-edit"`) on the Task tab. Open in a new tab is `a.bt.i` next to the close `button.bt.i`. The
buttons of the panels and of the files they draw (`tasks.js`, `pipeline.js`, `taskedit-*.js`, `acceptance.js`,
`linecomments.js`, `logviewer.js`, `modelpanel.js`, `taskcomments.js`, `taskquestions.js`) use no old class;
`PanelButtonSystemTests` renders both panels and fails on one, and `OldButtonClassGuardTests` keeps the files off its
allowlist. A needs-a-person state has no Edit button in the bar: the pencil is the way in.

## The bar per state

| State | Sentence | Primary | Second |
|---|---|---|---|
| Not triaged | Not triaged yet | Triage | |
| Agent-ready | Ready for an agent | Start | Queue |
| Triage is stale | The text changed after triage | Re-triage | |
| Needs a person | Waits on you, and what is missing | none; the pencil next to the title opens the edit form | |
| Queued, pool stopped or paused | Queued, the pool is stopped; the place in the queue | Run pool | |
| Running | The step and how long it runs, with the step dots | none; Stop as `.bt.dz` | |
| Merged | Merged in PR #n | Close task | |
| Closed | Closed and the day | none; Reopen as `.bt` | |

Close task is primary only when the task is merged. In every other state it waits in ⋯ with its confirm.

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

Built (task 787): the button reads "Run N open", not "Run N ready" (decided by the pool master). N is the group run's own
selection, every open leaf at any depth, from one helper (`GroupSelection.OpenLeaves` in `Operations.cs`) that
`PoolOperations.RunGroup`, the run summary and the task tree all use. The tree's group `counts` also carry `ready`
(open, agent-ready, no job running) and `open`; `done` is the merged count. A leaf node has `ready` too, for the row state.

## Names

Short verbs: Start, Queue (tooltip "Add to the pool queue"), Implement, Edit, Re-triage, Close task, Reopen,
Run pool, Stop. The same action has the same name on every panel ("Add to the pool" is gone).
