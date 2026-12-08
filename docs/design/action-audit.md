# Action audit (task 846)

Every control on Pool, Tasks, Inbox, Knowledge, Automations, Settings and the task panel, read from
`src/Autopilot.Web/wwwroot/js` on 2026-12-07. The rule numbers are those of
[actions.md](../knowledge/ui/actions.md): 1 links only navigate and say "Open", 2 actions are `.bt` buttons,
3 one primary per area, 4 rare actions under ⋯, 5 danger is `.bt.dz` with a confirm, 6 one label per action,
7 nothing hidden silently.

How a row is judged:

- "Link or button" is `link`, `button`, `field` (input, select, checkbox, radio, switch) or `disclosure` (summary).
- Selection controls (tabs, segmented filters, list rows, answer options, switches, menu items, disclosures) are not
  held to the `.bt` classes. Task numbers, names and tabs are links as they are (rule 1).
- A row that breaks two rules counts twice. For rule 3 an area is a dialog, a toolbar, a list row, a Settings
  section, and the task panel or the edit view as a whole.
- The shared confirm dialog, empty state and header are listed once at the end and are not counted against a page.

## Pool

| Page | Control | Link or button | Primary | Label | Breaks rule | File |
|---|---|---|---|---|---|---|
| Pool | Run the pool (toolbar) | button | yes | Run pool / Resume and run | none | pool.js, poolrun.js |
| Pool | Pause, running tasks finish | button | no | Pause pool | 2 | pool.js |
| Pool | Pause, running agents stop at once, no confirm | button | no | Pause now | 2, 5 | pool.js |
| Pool | Lift a pause (pause notice) | button | yes | Resume now | none | pool.js |
| Pool | Sign-in failure: go to the account | link | no | Settings → Claude Code account | 1 | pool.js |
| Pool | Sign-in failure: sign in | button | no | Sign in with another account | none | pool.js, claudeaccount.js |
| Pool | Account banner: lift the pause | button | no | Resume now | 2 | pausebanner.js |
| Pool | Account banner: sign in, a second primary next to the page's own | button | yes | Sign in with another account | 2, 3 | pausebanner.js |
| Pool | Account banner: check after the sign-in | button | no | Check again | 2 | pausebanner.js |
| Pool | Account banner: copy the sign-in command | button | no | Copy command | 2 | claudeaccount.js |
| Pool | Account banner: sign-in page, a link styled as a primary button | link | yes | Open the sign-in page | 2 | claudeaccount.js |
| Pool | Setup warning: turn it off | button | no | Turn the warning off | 2 | setupwarning.js |
| Pool | Hide the self-check strip | button | no | Hide | none | pool.js |
| Pool | Explain the self-check problem | button | no | Why? | none | pool.js |
| Pool | Progress legend: done, running, wait for you | link | no | "N done", "N running", "N wait for you" | 1 | pool.js |
| Pool | Progress legend: filter the queue | button | no | "N wait for a slot" and the like | none | pool.js |
| Pool | Tile "Waiting for you" | link | no | Waiting for you | 1 | pool.js |
| Pool | Open the final PR as a draft | button | no | Open the final PR (draft)… | 2 | poolintegration.js |
| Pool | The open final PR | link | no | Final PR (draft) ↗ | 1 | poolintegration.js |
| Pool | Merged tasks fold | disclosure | no | N tasks merged | none | poolintegration.js |
| Pool | Show every merge | button | no | Show all N / Show fewer | 2 | poolintegration.js |
| Pool | Task number in slots, queue and events | link | no | #101 | none | pool.js |
| Pool | Remove the queue filter | button | no | the group name × | 2 | pool.js |
| Pool | Queue head: to the Tasks page | link | no | Add tasks | 1 | pool.js |
| Pool | Empty queue: to the Tasks page, a link styled as a primary button | link | yes | Pick tasks | 1, 2 | pool.js, dom.js |
| Pool | Parked row | button | no | Put back | none | pool.js |
| Pool | Row that needs triage | button | no | Re-triage / Triage | none | pool.js |
| Pool | Long lists | button | no | Show all N / Show fewer / All events (N) | none | pool.js |
| Pool | Settings card: open the dialog | button | no | Change | none | pool.js |
| Pool | Run dialog: most tasks | field | no | Most tasks | none | pool.js |
| Pool | Settings dialog: save | button | yes | Save | 2 | pooleditor.js |
| Pool | Settings dialog: close | button | no | Close | 2 | pooleditor.js |
| Pool | Settings dialog: close cross | button | no | × | 2 | pooleditor.js |
| Pool | Settings dialog: self-check, signals, agents, overlap, hot files, switches, limits | field | no | the setting names | none | poolunattended.js |
| Pool | Settings dialog: project and pool model | button | yes | Save (a second primary in the dialog) | 3 | modelpanel.js |
| Pool | Schedule row: open the form | button | no | Set… / Change… | 2 | poolunattended.js |
| Pool | Schedule form: date, time, repeat, days, limits | field | no | the field names | none | poolunattended.js |
| Pool | Schedule form: install, a third primary in the dialog | button | yes | Review and schedule | 2, 3 | poolunattended.js |
| Pool | Schedule form: close it | button | no | Cancel | 2 | poolunattended.js |
| Pool | Schedule form: remove the scheduled run | button | no | Cancel the run | 2, 5 | poolunattended.js |

## Tasks

| Page | Control | Link or button | Primary | Label | Breaks rule | File |
|---|---|---|---|---|---|---|
| Tasks | Triage segments | button | no | All, Needs you, Ready, Not triaged | none | tasks.js |
| Tasks | Filter chips and search | field | no | State, Triage, Step, Label, Parent, search | none | tasks.js, tasks-filter.js |
| Tasks | Flat list toggle | button | no | Flat list | none | tasks.js |
| Tasks | Clear the filter | button | no | Clear | none | tasks.js |
| Tasks | Select mode toggle | button | no | Select | none | tasks.js |
| Tasks | Columns menu | disclosure | no | Columns ▾ | none | tasks.js |
| Tasks | Close merged tasks | button | no | Close tasks that are already merged | none | closemerged.js |
| Tasks | Group menu | disclosure | no | Group ▾ | none | tasks.js |
| Tasks | Group menu items | button | no | Group automatically, Undo last grouping | none | tasks.js |
| Tasks | New task | button | yes | New task | none | tasks.js |
| Tasks | New task form | button | yes | Add task / Cancel | none | tasks.js |
| Tasks | New task form: image | button | no | Add image | 2 | attachments.js |
| Tasks | Row twist | button | no | Expand / Collapse | none | task-row.js |
| Tasks | Row mark: triage from older rules | button | no | ↻ | 2 | tasks-table.js |
| Tasks | Bulk bar: move | button | no | Move | none | tasks.js |
| Tasks | Bulk bar: add to the queue | button | no | Add to the pool | 6 | tasks.js |
| Tasks | Bulk bar: triage | button | no | Triage again | 6 | tasks.js |
| Tasks | Bulk bar: stop and clear | button | no | Stop after this one, Clear selection | none | tasks.js |
| Tasks | Narrow panel | button | no | Close | none | tasks.js |
| Tasks | Group panel: run, disabled without saying why | button | yes | Run N open | 7 | tasks.js |
| Tasks | Group panel: ⋯ and its items | button | no | ⋯, New sub-group, Move group… | none | tasks.js |
| Tasks | Group panel: rows | button | no | task number and title | none | tasks.js |
| Tasks | Group panel: add a task | button | no | + Add a task to this group | none | tasks.js |
| Tasks | Group panel: run summary and forms | button | yes | Confirm, Add / Cancel | none | tasks.js |

## Inbox

Includes the old "Needs a person" page (`needs.js`), which also draws the question card of the task panel.

| Page | Control | Link or button | Primary | Label | Breaks rule | File |
|---|---|---|---|---|---|---|
| Inbox | Task number | link | no | #101 | none | inbox.js |
| Inbox | Paused row: to the pool | link | no | Open pool | none | inbox.js |
| Inbox | Paused row: sign in and resume | button | yes | Sign in again, Resume now | none | inbox.js |
| Inbox | Schedule row | link | no | Open Automations | none | inbox.js |
| Inbox | Parked and question rows | link | no | Open in Pipeline | none | inbox.js |
| Inbox | Parked row: note | field | no | Note for the retry | none | inbox.js |
| Inbox | Parked row: retry | button | yes | Retry with a note | 6 | inbox.js |
| Inbox | Parked row: ⋯ and its items | button | no | Take it myself, Close as done…, Close (not needed)… | none | inbox.js |
| Inbox | Done row: build | button | yes | Not done, build it | 6 | inbox.js |
| Inbox | Done row: ⋯ | button | no | Close task… | none | inbox.js |
| Inbox | Question row: open it | button | yes | Answer | none | inbox.js |
| Inbox | Open question: options and note | field | no | Add a note / Write an answer | none | inbox.js |
| Inbox | Open question: save | button | yes | Save answer | none | inbox.js |
| Inbox | Asked again: ⋯ | button | no | Back to the pool with a note, Close task… | none | inbox.js |
| Inbox | Asked again: a link that stands for the Edit action | link | no | Edit the task | 1, 6 | inbox.js |
| Inbox | Answered list: row and undo | button | no | Undo, Show all N | none | inbox.js |
| Inbox | Needs page: reload | button | no | Refresh | 2 | needs.js |
| Inbox | Needs page: triage all, disabled without saying why | button | yes | Triage all answered | 2, 6, 7 | needs.js |
| Inbox | Needs page: continue after saving | field | no | triage the task again and put it in the pool | none | needs.js |
| Inbox | Needs card: options and note | field | no | A, B, C and a note | none | needs.js |
| Inbox | Needs card: save | button | yes | Save and continue / Save answer | 2 | needs.js |
| Inbox | Needs card: triage | button | no | Triage again | 2, 6 | needs.js |
| Inbox | Needs card: a link styled as a button | link | no | Open task | 2 | needs.js |
| Inbox | Needs page empty state: a link styled as a primary button | link | yes | Back to the pipeline | 1, 2 | needs.js, dom.js |

## Knowledge

| Page | Control | Link or button | Primary | Label | Breaks rule | File |
|---|---|---|---|---|---|---|
| Knowledge | Pending changes list | button | no | N changes pending ▾ | none | knowledge.js |
| Knowledge | Analyze (a ghost button that starts an agent; asks first) | button | no | Analyze the repository… | none | knowledge-analysis.js |
| Knowledge | Add a skill, new entry | button | yes | Add skill, New entry | none | knowledge.js |
| Knowledge | Search, results, tree, proposals and ask rows | button | no | Proposals to review, Ask a question | none | knowledge.js, knowledge-search.js, knowledge-tree.js |
| Knowledge | Proposal: toggle and sources | button | no | the proposal sentence, #101 | none | knowledge-proposals.js |
| Knowledge | Proposal: decide | button | yes | Accept, Reject | none | knowledge-proposals.js |
| Knowledge | Proposal diff | button | no | Show all N lines | none | knowledge-proposals.js |
| Knowledge | Reader: edit pencil (the tooltip says why when off) | button | no | Edit this entry | none | knowledge.js |
| Knowledge | Reader: delete | button | no | Delete | none | knowledge.js |
| Knowledge | Reader: source page and pull request | link | no | Open …, Open the pull request ↗ | none | knowledge-reader.js |
| Knowledge | Reader and answer: related entries | link | no | the entry title | none | knowledge-reader.js, knowledge-ask.js |
| Knowledge | Editor fields | field | no | title, kind, tags, status, text | none | knowledge-editor.js |
| Knowledge | Editor actions | button | yes | Save / Create entry, Discard | none | knowledge-editor.js |
| Knowledge | Ask form | button | yes | Ask, Cancel, New entry | none | knowledge-ask.js |
| Knowledge | Narrow screen | button | no | ‹ Back | none | knowledge.js |

## Automations

| Page | Control | Link or button | Primary | Label | Breaks rule | File |
|---|---|---|---|---|---|---|
| Automations | New schedule (toolbar) | button | no | New schedule | none | automations.js |
| Automations | Empty state and templates | button | yes | New schedule, template names | none | automations.js |
| Automations | Import banner and panel | button | yes | Import, Import ticked | none | automations.js |
| Automations | Pool schedule row | link | no | the schedule name | none | automations.js |
| Automations | Row and its switch | field | no | on or off | none | automations.js |
| Automations | Form fields, days, MCP servers | field | no | the field names | none | automations.js |
| Automations | Form: save | button | yes | Create / Save | none | automations.js |
| Automations | Form: run | button | no | Run now | none | automations.js |
| Automations | Form: delete | button | no | Delete | none | automations.js |
| Automations | Panel close | button | no | × | 2 | automations.js |
| Automations | Run line opens the log | button | no | time and summary | none | automations.js |

## Settings

| Page | Control | Link or button | Primary | Label | Breaks rule | File |
|---|---|---|---|---|---|---|
| Settings | Search and results | field | no | Search all settings | none | settings.js |
| Settings | Project name: save | button | yes | Save name | 2 | settings.js |
| Settings | Section list | button | no | the section names | none | settings.js |
| Settings | Unsaved bar: save | button | yes | Save <section> | 2 | settings.js |
| Settings | Unsaved bar: undo | button | no | Undo | 2 | settings.js |
| Settings | Reset a pool, default or trust value | button | no | Reset to default | 2 | settings.js |
| Settings | Reset a naming value | button | no | Reset to default | 2 | naming.js |
| Settings | Help toggle | button | no | more / less | 2 | setupform.js |
| Settings | Check a section or the naming | button | no | Check | 2 | settings.js, naming.js |
| Settings | Read the repository again | button | no | Detect from the repository | 2 | settings.js |
| Settings | Check output | button | no | Copy output | 2 | setupform.js |
| Settings | Wizard fields, models, trust, sources | field | no | the field names | none | setupform.js, settings.js, repoassets.js |
| Settings | Azure DevOps preview and paging | button | no | Preview work items, Previous, Next | 2 | setupform.js |
| Settings | Connect Azure DevOps | button | yes | Connect Azure DevOps | 2 | connect.js |
| Settings | Back to local tasks | button | no | Use local tasks instead | 2 | connect.js |
| Settings | Import: preview and run | button | yes | Preview import (nothing is written), Import tasks | 2 | importpanel.js |
| Settings | Import failure: command | button | no | Copy command | 2 | importpanel.js |
| Settings | GitHub intake: labels and interval | button | no | ✕, 15 min, 1 h | 2 | intakepanel.js |
| Settings | GitHub intake: save | button | yes | Save | 2 | intakepanel.js |
| Settings | GitHub intake: check, disabled without saying why | button | no | Check now | 2, 7 | intakepanel.js |
| Settings | Webhook: save | button | yes | Save | 2 | notifypanel.js |
| Settings | Webhook: drop the secret without a confirm | button | no | Remove stored secret | 2, 5 | notifypanel.js |
| Settings | Models: save, a second primary in the Agent section | button | yes | Save | 3 | modelpanel.js |
| Settings | Releases: add | button | no | Add a release | 2 | releasessettings.js |
| Settings | Releases: remove | button | no | Remove this release | 2 | releasessettings.js |
| Settings | Releases: save, disabled without saying why | button | yes | Save releases | 2, 7 | releasessettings.js |
| Settings | Context documents: new file | button | no | Start a new document | 2 | settings.js |
| Settings | Context documents: save, disabled without saying why | button | yes | Save document | 2, 3, 7 | settings.js |
| Settings | Raw JSON | button | no | Apply JSON | 2 | settings.js |
| Settings | Folds | disclosure | no | More options, Show advanced settings, Raw JSON | none | settings.js |
| Settings | Account: sign in and check | button | no | Sign in again, Check again | 2 | claudeaccount.js |
| Settings | Account not signed in: a second primary | button | yes | Sign in again | 2, 3 | claudeaccount.js |
| Settings | Update: check and remember the folder | button | no | Check for updates, Remember | 2 | update.js |
| Settings | Update: start, one more primary in Advanced | button | yes | Update | 2, 3 | update.js |

## Task panel

The shared panel of the Tasks and the Pipeline page, with the full edit page. The question card is `needs.js`,
counted under Inbox.

| Page | Control | Link or button | Primary | Label | Breaks rule | File |
|---|---|---|---|---|---|---|
| Task panel | Tabs | button | no | Task, Pipeline, System diff | none | pipeline.js |
| Task panel | Open in a new tab, close | link | no | ↗, Close the panel | none | pipeline.js |
| Task panel | Task number, meta and parent links | link | no | #101 | none | pipeline.js, tasks.js |
| Task panel | Edit pencils | button | no | Edit | none | pipeline.js |
| Task panel | Next-step bar | button | yes | Triage, Start, Queue, Re-triage, Close task, Reopen, Stop | none | nextbar.js |
| Task panel | Next-step bar: Run pool is a link styled as a primary button | link | yes | Run pool | 2 | nextbar.js |
| Task panel | ⋯ menu | button | no | Re-triage, Start now, Queue, Close task | 6 | nextbar.js |
| Task panel | Models line | link | no | Change in project settings | 1 | modelpanel.js |
| Task panel | Acceptance tests and long texts | button | no | Edit, Add acceptance tests, Show N more | none | acceptance.js, taskcomments.js |
| Task panel | Description images and mockups | link | no | Open the mockup in a new tab ↗, image tiles | none | attachments.js |
| Task panel | Image viewer | button | no | ‹, ›, ×, Open original | 2 | imageviewer.js |
| Task panel | Edit form and comment | button | yes | Save changes, Cancel, Add comment | none | tasks.js |
| Task panel | History fold | disclosure | no | History | none | tasks.js |
| Task panel | Decide the draft, a second primary under the bar | button | yes | I merged it, I rejected it | 3 | pipeline.js |
| Task panel | Gate report | link | no | Open the diff | none | pipeline.js |
| Task panel | Changed answer and next step of a result | button | yes | Change answer, Save, Cancel | none | taskquestions.js |
| Task panel | Log: open, fold, load earlier | button | no | Open log, Load earlier | none | pipeline.js, logviewer.js |
| Task panel | Log toolbar and files | button | no | Wrap, Copy, Copy all, Download | 2 | logviewer.js |
| Task panel | Diff scope | button | no | Whole branch, Implement and the like | 2 | pipeline.js |
| Task panel | Line comments: add, edit, send again | button | no | +, Edit, Send again, Try again | none | linecomments.js |
| Task panel | Line comments: delete without a confirm | button | no | Delete | 5 | linecomments.js |
| Task panel | Line comment form, save disabled without saying why | button | yes | Save comment, Cancel | 2, 7 | linecomments.js |
| Task panel | Rework, a second primary under the bar | button | yes | Start rework… | 3 | linecomments.js |
| Task panel | Edit page: save and discard, disabled without saying why | button | yes | Save, Discard | 7 | taskedit-header.js |
| Task panel | Edit page: tracker link styled as a primary button | link | yes | Open in tracker | 2 | taskedit-header.js |
| Task panel | Edit page: pool card | button | yes | Add, Remove, Unpark | 3, 6 | taskedit-pool.js |
| Task panel | Edit page: spec tab | button | yes | Add to the pool | 3, 6 | taskedit-spec.js |
| Task panel | Edit page: comment | button | yes | Post | 3 | taskedit-tabs.js |
| Task panel | Edit page: save-failed banner | button | no | Try again, Copy my text, Reload and compare | 2 | taskedit.js |
| Task panel | Edit page: labels, paths, parent, editor modes | button | no | Add, Move, ×, Write, Preview | none | taskedit-labels.js, taskedit-paths.js, taskedit-parent.js, taskedit-editor.js |
| Task panel | Edit page on a phone | button | no | ‹, More, Cancel | 2 | taskedit-phone.js |

## Shared parts (not counted)

| Part | Control | Breaks rule | File |
|---|---|---|---|
| Confirm dialog `ask()` | Cancel and confirm are not `.bt`; danger is a filled `danger` class | 2, 5 | dom.js |
| Empty state `emptyState()` | The action is `btn primary` or `primary`, also when it is a link | 2 | dom.js |
| Live indicator | Refresh icon button is not `.bt` | 2 | dom.js |
| Autopilot mode dialog | Turn on Autopilot mode and Cancel are not `.bt` | 2 | settingsautopilot.js |
| Update pill and pop-up | Update, Hide for now, Cancel (`link`), Reload the page | 2 | update.js |
| Feedback dialog | Preview and open GitHub, Cancel | 2 | feedback.js |

## Worst pages

Rule breaks counted from the tables above:

| Page | Rule breaks |
|---|---|
| Settings | 37 |
| Pool | 30 |
| Task panel | 20 |
| Inbox | 14 |
| Tasks | 5 |
| Automations | 1 |
| Knowledge | 0 |

The three worst are **Settings (37)**, **Pool (30)** and **the task panel (20)**. They are redrawn in
[action-language-mockup.html](action-language-mockup.html). The task panel's count includes the edit view
(`taskedit*.js`, 9 breaks); the panel alone has 11, fewer than the Inbox.

One follow-up task per page. Each removes its files from the allowlist of `OldButtonClassGuardTests`:

1. **Settings**: one save per section, Reset to default as `.bt.g`, a reason next to every disabled save. Removes
   `claudeaccount.js`, `connect.js`, `importpanel.js`, `intakepanel.js`, `naming.js`, `notifypanel.js`,
   `releasessettings.js`, `settings.js`, `setupform.js`, `update.js`.
2. **Pool**: one primary in the toolbar and in the dialog, rare actions under ⋯, a confirm for Pause now. Removes
   `pausebanner.js`, `pooleditor.js`, `poolintegration.js`, `poolrun.js`, `poolunattended.js`.
3. **Task panel**: Run pool as a button, one primary under the next-step bar, a confirm for deleting a line comment,
   and the question card with `.bt` buttons. Removes `needs.js`.

Later, not among the three: `dom.js` goes with the shared dialog and empty state. The other files on the allowlist (`decisions.js`, `feedback.js`, `home.js`, `projectchecklist.js`,
`projects.js`, `settingsautopilot.js`, `wizard.js`) belong to pages outside this audit. `claudeaccount.js` also draws
controls on the Pool page, so the Settings task goes first.
