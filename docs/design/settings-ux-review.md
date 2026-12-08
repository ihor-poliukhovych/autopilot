# Settings page: UX review and a task-first layout (task 837)

Design only. No page code changes here. The action rules are those of
[docs/knowledge/ui/actions.md](../knowledge/ui/actions.md); this review adds none of its own. The proposed layout is
drawn in [settings-mockup.html](settings-mockup.html) (the same file as `task-837-mockup.html`).

The owner's pains: too many controls; links and buttons mixed for the same kind of action; not clear what to press.

## The page today

- A left list of nine sections (`SECTIONS` in `js/settingsmodel.js`): General, Build and tests, Access and safety,
  Tasks and tracker, Pool, Releases, Agent, Context and skills, Advanced. One section is on screen at a time.
- A search over all settings (`js/settingssearch.js`).
- A Save per section in a sticky "Unsaved changes" bar (`paintBar` in `js/settings.js`).

So the page is **not** one Save for the whole page. The problem is what sits next to that Save and inside the sections:

- **Extra Saves** with their own button and their own request: Save name, the models Save, Save releases, the schedule
  ("Review and schedule"), the intake Save, the notifications Save, Save document, and Remember (update clone).
- **Mixed controls**: bare buttons, `button.link`, `button.primary`, `sm`, `danger`, `toggle-pill`, one `.bt p`, and one
  link dressed as a primary button.
- **The same thing in two places**: the project name (left column and General), the model of each role (two blocks in
  Agent), the task source (a "Connect Azure DevOps" button and a radio choice).

## Five jobs

How they are counted: from the Settings tab already open (General is shown); every click, plus Save and any confirm; a
list choice is two clicks (open, pick); typing is not a click; a search is one click plus typing, then one click on the
result. Scroll is in screens at 1280×800, light theme. **The scroll numbers are estimates from the markup and CSS, not
measurements** (see "Screenshots").

| Job | Today: clicks | Today: scroll | Proposed: clicks | What changes |
|---|---|---|---|---|
| 1. Change a model (implementer) | 4: Agent, open list, pick, Save Agent | about 2 screens | 4: "Change a model", open list, pick, Save Agent | No scroll: the link goes to the field. One model block instead of two, so there is one Save. |
| 2. Let the agent write to a folder | 3: Access and safety, the Writable paths box, Save | 0 | 3: "Let the agent write to a folder", folder box (Enter adds), Save | Path chips with ✕ instead of a text box of patterns. A very wide pattern still asks to confirm (+1). |
| 3. Set the pool budget | 3: Pool, "Most agent runs per day", Save Pool | 0 | 2: "Set the pool budget" (focus lands in the field), Save Pool | One click less. The schedule next to it saves with Save Pool too. |
| 4. Connect the tracker | 6: Tasks and tracker, Connect Azure DevOps, three fields (organization, project, repository), Save | about 0.5 screen | 6: "Connect the tracker", Azure DevOps, three fields, Save | Same clicks. One choice instead of a primary button plus a radio, and one primary on screen. |
| 5. Turn on a repository file | 3: Context and skills, the switch, Save | 0 to 0.5 screen | 3: "Turn on a repository file", the switch, Save | Same clicks. Save document no longer sits as a second primary under the switches. |

The clicks hardly change: the layout already had sections. The gain is less scrolling, one primary to press and no
second Save that a person can miss.

Search does not help job 1 or job 5 today: `jump` (`settings.js:53-61`) finds a field only by `data-default-for` or
`data-pool-field`. The model lists and the repository switches have neither, so a result opens the section at its title.
The "I want to…" links need a mark on every target field.

## Every control

Scope: every link, button and disclosure the Settings page draws, including those that show only in some states and the
confirm dialog it opens. Form fields (text boxes, lists, checkboxes, radios, the agents slider) are not actions and are
not listed. `js/settingsautopilot.js` draws nothing on this page: its switch is in the site header and its line is on the
Pool page. The header's own controls (project switch, update pill) are not part of the page.

"Rule" is the number in `actions.md`. "bare" means a button with no class. Files are in `src/Autopilot.Web/wwwroot/js`.

| Section | Control label | Source file:line | Element (a or button) | Class today | Primary? | Breaks rule | Proposed |
|---|---|---|---|---|---|---|---|
| Left column | Section rows (nine) | settings.js:44 | button | `set-row` | no | 1, 2 | `<a class="set-row">` |
| Left column | Search results | settings.js:66 | button | `set-result` | no | 1, 2 | `<a>` to the field |
| Left column (every section) | Save name | settings.js:76 | button | `primary` | yes | 1, 3 | Removed; Display name saves with Save General |
| Every section, when changed | Save <Section> | settings.js:121 | button | `primary` | yes | 1 | `.bt.p`, always shown, disabled when clean |
| Every section, when changed | Undo | settings.js:123 | button | bare | no | 1, 5 | `.bt.g` |
| Pool | Reset to default (pool rows) | settings.js:185 | button | `link` | no | 1, 2 | `.bt.g` |
| General, Build, Access | Reset to default (fields) | settings.js:233 | button | `link` | no | 1, 2 | `.bt.g` |
| Access and safety | Reset to default (trust) | settings.js:258 | button | `link` | no | 1, 2 | `.bt.g` |
| General, Build, Access, Tasks, Agent | Check | settings.js:266 | button | bare | no | 1 | Under ⋯ |
| General, Build, Access | Detect from the repository | settings.js:269 | button | bare | no | 1 | Under ⋯ |
| Pool | More options | settings.js:211 | summary (disclosure) | none | no | none | `.bt.g` "Show more options" |
| General, Build, Access | More options (only when it has fields) | settings.js:244 | summary (disclosure) | none | no | none | `.bt.g` "Show …" |
| Advanced | Show advanced settings | settings.js:296 | summary (disclosure) | none | no | none | `.bt.g` |
| Advanced | Raw JSON | settings.js:316 | summary (disclosure) | none | no | none | ⋯ "Raw JSON…" |
| Advanced | Apply JSON | settings.js:307 | button | bare | no | 1 | Inside the "Raw JSON…" dialog |
| Context and skills | Start a new document | settings.js:394 | button | bare | no | 1 | `.bt`, opens the document dialog |
| Context and skills | Save document | settings.js:382 | button | `primary` | yes | 1, 3 | `.bt.p` of the document dialog |
| Build, Access, Agent and more | more / less (field help) | setupform.js:51 | button | `link help-toggle` | no | 1 | `.bt.g` |
| Tasks and tracker | Preview work items | setupform.js:401 | button | bare | no | 1 | Under ⋯ |
| Tasks and tracker | Previous (preview pages) | setupform.js:396 | button | bare | no | 1 | `.bt` |
| Tasks and tracker | Next (preview pages) | setupform.js:397 | button | bare | no | 1 | `.bt` |
| Sections with Check | Copy output | setupform.js:496 | button | `sm` | no | 1 | `.bt` |
| Sections with Check | Full output (N lines) | setupform.js:511 | summary (disclosure) | none | no | none | Keep |
| Tasks and tracker | Connect Azure DevOps | connect.js:26 | button | `primary` | yes | 1, 3 | Removed; segmented "Written here / Azure DevOps" |
| Tasks and tracker | Use local tasks instead (the Settings page never reaches this state) | connect.js:17 | button | bare | no | 1 | Removed |
| Tasks and tracker | Preview import (nothing is written) | importpanel.js:11 | button | bare | no | 1 | ⋯ "Import tasks…" opens the preview |
| Tasks and tracker | Import tasks | importpanel.js:12 | button | `primary` | yes | 1, 3 | `.bt.p` of the import dialog |
| Tasks and tracker | Copy command (failed import) | importpanel.js:20 | button | bare | no | 1 | `.bt` |
| Tasks and tracker | ✕ (remove a label) | intakepanel.js:23 | button | `sm` | no | 1 | `.bt.i` |
| Tasks and tracker | 5 min … 1 h (check every) | intakepanel.js:30 | button | `toggle-pill` | no | 1 | `segmented()` |
| Tasks and tracker | Save (intake) | intakepanel.js:44 | button | `primary sm` | yes | 1, 3 | Removed; folded into Save Tasks and tracker |
| Tasks and tracker | Check now | intakepanel.js:45 | button | `sm` | no | 1 | ⋯ "Check GitHub intake now" |
| Task page, not Settings | Change in project settings | modelpanel.js:43 | a | `tm-change` | no | 2 (label does not say "Open …") | "Open project settings" |
| Agent | Save (models) | modelpanel.js:75 | button | `bt p` | yes | 3 | Removed; folded into Save Agent |
| Releases | Add a release | releasessettings.js:66 | button | bare | no | 1 | `.bt` |
| Releases | Remove this release | releasessettings.js:34 | button | `link` | no | 1, 2, 4 | `.bt.dz` with a confirm |
| Releases | Save releases | releasessettings.js:13 | button | `primary` | yes | 1 | Removed; Save Releases |
| Pool | Set… / Change… (schedule) | poolunattended.js:217 | button | `sm` | no | 1 | Removed; the fields are in the section |
| Pool | Review and schedule | poolunattended.js:198 | button | `primary` | yes | 1, 3 | Removed; Save Pool shows the same confirm |
| Pool | Cancel (close the schedule form) | poolunattended.js:214 | button | `secondary` | no | 1 | Removed |
| Pool | Cancel the run | poolunattended.js:185 | button | `danger sm` | no | 1 | Last under ⋯, `.bt.dz`, confirms |
| Advanced | Reset to default (naming, three) | naming.js:132 | button | `link` | no | 1, 2 | `.bt.g` |
| Advanced | Check (naming) | naming.js:139 | button | bare | no | 1 | ⋯ "Check naming" |
| Advanced | Save (notifications) | notifypanel.js:16 | button | `primary sm` | yes | 1, 3 | Removed; folded into Save Advanced |
| Advanced | Remove stored secret | notifypanel.js:15 | button | `sm` | no | 1, 4 (no confirm) | `.bt.dz` with a confirm |
| Advanced | Sign in again | claudeaccount.js:153 | button | bare | no | 1 | `.bt` |
| Advanced | Check again | claudeaccount.js:151 | button | bare | no | 1 | `.bt` |
| Advanced | Sign in again (failure banner) | claudeaccount.js:104 | button | `primary sm` | yes | 1, 3 | `.bt` |
| Advanced | Copy command | claudeaccount.js:68 | button | `sm` | no | 1 | `.bt` |
| Advanced | Open the sign-in page | claudeaccount.js:75 | a | `button primary` | yes | 1, 2, 3 | Plain link "Open the sign-in page ↗" |
| Advanced | Check for updates | update.js:230 | button | bare | no | 1 | `.bt` |
| Advanced | Update | update.js:251 | button | `primary` | yes | 1, 3 | `.bt`, opens the Update dialog |
| Advanced | Remember (clone folder) | update.js:211 | button | bare | no | 1 | `.bt` (see "Open points") |
| Advanced, update running | Pause, update when the agents finish | update.js:39 | button | `primary` | yes | 1, 3 | `.bt.p` of the Update dialog |
| Advanced, update running | Update now, stop the agents | update.js:41 | button | `danger` | no | 1 | `.bt.dz`, confirms as today |
| Advanced, update running | Cancel | update.js:76 | button | `link` | no | 1, 2 | `.bt` |
| Advanced, update done | Reload the page | update.js:100 | button | bare | no | 1 | `.bt` |
| Advanced | What's new | update.js:139 | a | none | no | 2 (label does not say "Open …") | "Open what's new ↗" |
| Advanced | The new commits | update.js:146 | summary (disclosure) | none | no | none | Keep |
| Confirm dialog | Cancel (or Back) | dom.js:87 | button | bare | no | 1 | `.bt` |
| Confirm dialog | Save anyway, Install, Cancel it, Stop and update | dom.js:88 | button | `primary` or `danger` | yes unless danger | 1 | `.bt.p` or `.bt.dz` (shared with other pages) |

## What breaks the rules

**Rule 1, only the `.bt` family.** Every button in the table except the models Save breaks it. `OldButtonClassGuardTests`
sees only part of this (`link`, `lnk`, `outline`, `primary`, `btn`); bare buttons, `sm`, `danger`, `secondary`,
`toggle-pill`, `set-row` and `set-result` pass the guard and still are not `.bt`.

- `primary`: Save name, Save <Section>, Save document, Connect Azure DevOps, Import tasks, intake Save, Save releases,
  Review and schedule, notifications Save, Sign in again (banner), Open the sign-in page, Update, Pause, update when the
  agents finish, the confirm button of the dialog.
- `link`: Reset to default (settings.js, naming.js), more / less, Remove this release, Cancel (update).
- `sm` and others: Copy output, ✕, Check now, Set… / Change…, Cancel the run, Remove stored secret, Copy command.

**Rule 2, `<a>` only navigates and an action is never `button.link`.**

- A link styled as a primary button: Open the sign-in page (`a.button.primary`).
- Buttons used to navigate: the section rows (`button.set-row`) and the search results (`button.set-result`).
- `button.link` used for an action: Reset to default (four places), Remove this release, Cancel (update).
- Links whose label does not say "Open …": What's new, Change in project settings (on the task page).

**Rule 3, at most one primary per area.** Save name sits in the left column, so it adds a primary to every section.
Primaries that can be on screen together:

| Section | Primaries at once | Which |
|---|---|---|
| General, Build and tests, Access and safety | 2 | Save name, Save <Section> |
| Tasks and tracker, local source | up to 4 | Save name, Connect Azure DevOps, intake Save, Save Tasks and tracker |
| Tasks and tracker, Azure DevOps source | up to 3 | Save name, Import tasks (after a preview), Save Tasks and tracker |
| Pool | up to 3 | Save name, Review and schedule (form open), Save Pool |
| Releases | 2 | Save name, Save releases |
| Agent | up to 3 | Save name, models Save, Save Agent |
| Context and skills | up to 3 | Save name, Save document, Save Context and skills |
| Advanced | 4 or more | Save name, notifications Save, Update (when behind), Save Advanced; also the sign-in banner and link |

**Rule 4, danger is `.bt.dz` and asks to confirm.** Remove stored secret removes at once with no confirm. Remove this
release changes only the draft, but looks like a link and does not ask.

**Rule 5, `.bt.g` for in-place view changes.** Undo is a bare button.

Rules 6 and 7 have no break on this page.

## The proposal

Option (a): keep the left list and the Save per section, and fix what is inside the sections.

- The section rows are links. Under them an "I want to…" card links to the five jobs.
- Each section has one primary, **Save <Section title>**, in the bar at the bottom. It is disabled with "Nothing to
  save" while the section is clean.
- Rare actions go under ⋯ in the section head; a danger item is last, in red, and confirms. A section with no rare
  action has no ⋯.
- Undo and Reset to default are `.bt.g`.
- On a phone `#/settings` is the list, and a section is its own view with "‹ All sections".

| Section | Primary | Under ⋯ | Folded into Save | Removed |
|---|---|---|---|---|
| General | Save General | Check; Detect from the repository | Project name (Display name) | The "Project name" card and Save name in the left column |
| Build and tests | Save Build and tests | Check; Detect from the repository | nothing | nothing |
| Access and safety | Save Access and safety | Check; Detect from the repository | nothing | nothing |
| Tasks and tracker | Save Tasks and tracker | Check; Preview work items; Import tasks…; Check GitHub intake now | Task source; GitHub intake Save | Connect Azure DevOps; Use local tasks instead; the "Current source" card |
| Pool | Save Pool | Cancel the scheduled run… (only when one is set) | The schedule | Set… / Change…, Review and schedule, the form's Cancel |
| Releases | Save Releases | no ⋯ | Save releases | The separate Save releases button |
| Agent | Save Agent | Check | The models Save (model for every role, effort, role models) | The second block of model lists |
| Context and skills | Save Context and skills | no ⋯ | nothing | The document editor on the page: a document opens in a dialog with its own Save document |
| Advanced | Save Advanced | Check naming; Raw JSON… | Notifications Save | The Raw JSON disclosure |

In Advanced, Update, Sign in again and Check again stay as secondary `.bt`; Remove stored secret is `.bt.dz` with a
confirm; the Update dialog keeps its own primary.

The Agent ⋯ in the mockup also shows "Reset all of Agent to defaults…". That action does not exist today. It is drawn
only to show where a confirm-type action would sit; Step 2 may drop it.

The tracker keeps taking only the **names** of environment variables. A change to how credentials are entered is a
security matter for a person to check in Step 2.

## Found while reading the code

Read from the code, not reproduced in a browser. Step 2 should confirm and fix them.

1. **Models can be undone by the section Save.** The models panel saves on its own (`modelpanel.js:84-86`) and does not
   update the page's draft. A later Save Agent sends the role models the page loaded earlier (`settings.js:141`).
2. **The Pipeline list is in Agent but belongs to Advanced.** `pipeline` is not in Agent's `fields`
   (`settingsmodel.js:28-31`), so Advanced's "everything else" takes it: changing it in Agent shows no save bar there
   and marks Advanced as changed.
3. **Search does not reach some fields** (see "Five jobs").

## Screenshots

**There are none yet.** Taking them needs a headless browser, and the run that wrote this review was not allowed to
start one or install one. The committed `tools/ui-verify/baselines/settings.*.png` were not copied: they show a local
user folder in the "Repository folder" field and predate the Releases section.

To add them: run the page with neutral sample data (project `sample-project`, paths `src/`, `tests/`, `docs/`, email
`agent@example.com`, a repository folder with no user name in its path), take each section at 1280×800 in light theme,
save them as `docs/design/settings-*.png`, link them here, and replace the scroll estimates with measured values.

## Open points

- **Save over two requests.** Intake, models, the schedule, notifications and releases have their own endpoints. One
  section Save sends several requests, so Step 2 must say which part failed in the "Not saved." banner and keep that
  part unsaved.
- **Workspace settings in Advanced.** Remember (clone folder) and the daily update check are settings of this computer,
  not of the project, and save at once. This proposal leaves them outside Save Advanced.
- **Tab order.** The task asks for fields, then ⋯, then Undo and Save, but ⋯ is drawn in the section head, which comes
  before the fields in the page. Step 2 should keep the order the eye sees (head ⋯, fields, Undo, Save) unless the
  owner wants otherwise.

## Step 2

A follow-up task implements the layout. Files it will touch:

- `settings.js`, `settingspool.js`, `setupform.js`, `releasessettings.js`, `connect.js`, `importpanel.js`,
  `intakepanel.js`, `modelpanel.js`, `notifypanel.js`, `naming.js`, `poolunattended.js`, `claudeaccount.js`,
  `update.js`
- Likely also `settingsmodel.js` and `settingssearch.js` (links to fields, the `pipeline` field), `app.css`, `dom.js`
  (the dialog buttons) and `OldButtonClassGuardTests` (each migrated file leaves the allowlist).
- `setupform.js` is shared with the add-project wizard, `poolunattended.js` with the Pool page, and `update.js` and
  `claudeaccount.js` with the header and the Inbox. Check those pages too.

Other tasks add fields to these sections and must follow the same one-Save rule:

- #777 `pool.maxWaitingForYou`: Pool, saved by Save Pool.
- #801 `closeOnMerge` checkbox: Tasks and tracker (already in `intakepanel.js:69`), saved by Save Tasks and tracker.
- #824 project settings in git: the section it adds fields to (General is the natural place), saved by that section's
  Save.
