---
title: The new look, shared base (tokens, fonts, buttons, chips, header)
kind: feature
tags: [ui, design, tokens, css, components, header]
status: current
updated: 2026-12-26
sources: [570, 344, 770, 771, 1215]
roles: [implementer, reviewer]
---
# The new look: the shared base

## Links and state pills (task 1215)

One look on every page; tokens and their values are unchanged (`PaletteTests` pin them).

**Four kinds of link**
- A record name (a task, a project) is `a.rec`: the text colour, no underline at rest, underline on hover and on
  `:focus-visible`, the 2px blue ring kept. A title that is plain text in a clickable row gets the same underline from
  the row's hover and focus.
- An action in a list (Open log, Gate report ↓, Put back, Answer) is `--link`, never underlined; hover and focus show
  a `--sel` tint. `.toast.undo .bt.g` is not a list action and stays.
- A link in running text (`.md a`, `p a`) is always underlined.
- A link to another site (`target="_blank"`) ends its label with ` ↗`, once.

**State pills.** `.pill` is the one class for a text state: `--pc` colour on 14% of itself (`color-mix`), 22px
(24px on a phone), 600 11.5px, no border. It never uses the `--*-soft` tokens. Tones: `ok` green (good), `warn`
amber (asks for attention; fill from `--amber`, text `--amber-text`), `bad` red (late or failed), `agent` violet
(made by an agent, for example Merged), `run` blue (running; text `--link`), bare `.pill` grey (neutral). The older
tone words (`done ready g`, `need human am a parked`, `rd r problem`, `b info`, `mu idle none`) map to these.
A pill always holds a word (a count may follow it), never only a dot, an icon or a colour; a missing word reads
"Unknown". A pill is not interactive. Elements keep their own class and `data-part` and add `pill <tone>`;
`badge()` keeps its class string and `.badge` draws the same pill. Step dots and status dots stay as they are.

**One main button per region** (`.bt.p`): see `actions.md`.

Part 1 of the UI redesign (#570, D-050). Every page builds on this base; the page layouts are parts 2-5
(#571 Pipeline and its detail panel, #572 Tasks, #573 Inbox, #574 Pool). The design is the Claude Design canvas
"Autopilot UI" (boards Pipeline, Detail, Tasks, Inbox, Pool and Components, each dark and light); the look copies
the reference dashboard the owner likes. Use these classes and helpers; do not add a second copy on a page.

## Tokens and fonts (`app.css`, top)

- Colours: the design's tokens, `--page --surface --raised --log --line --line-soft --text --muted --faint
  --blue --blue-hover --link --green --amber --amber-text --red --violet --unlit --track --q-bg --sel`, light first,
  dark in the `prefers-color-scheme` block and `:root[data-theme="dark"]` (keep the two dark blocks equal). Values
  and contrast: `docs/ui-tokens.md`. Light `--faint` is `#6f6d6b` (the reference `#8a8886` fails AA).
- Tints: `--blue-soft --green-soft --amber-soft --red-soft` are `color-mix` of the colour, so they follow the theme.
- Blue text uses `--link`, a blue fill or border `--blue`. Text on a blue or violet fill is `var(--surface)`.
- Fonts: `var(--sans)` = `Sep, Overpass, "Segoe UI", system-ui, sans-serif`, `var(--mono)` = `"Overpass Mono", ...`.
  `Sep` is a small face for U+0060, U+00A8, U+00B4 and U+00B7: Overpass draws the backtick, diaeresis, acute and middle dot with zero width ("Approve ·Gate", "`init`" shown as "ìnit").
  Never write a proportional stack by hand; use `var(--sans)`. Body is 14px/1.5 with tabular numbers.
- Overpass and Overpass Mono are served by the app from `wwwroot/fonts` (latin subset, one variable-weight woff2
  per family, licence `fonts/OFL.txt`); an installed copy is used first. The content policy (`default-src 'self'`)
  and `SecurityTests` forbid linking Google Fonts, so keep them local.
- Old names are gone (`--bg --surface-2 --border --accent --ok --warn --bad --run --code-bg` and their `-soft`);
  a test fails if one comes back.

## Layout

- One centred column: `--page-max` 1440px and `--page-pad` 24px (16px at 640px and below). `.topbar`, `.tabs`,
  `main` and the footer use both; no page widens `main` (the Tasks page included).
- Header (`index.html`): ring brand, then on the right Project select, the run chip (`#status-chip`), the Autopilot
  mode switch (`.apm`, role=switch), the theme icons (`.theme-icons`, auto / light / dark with `aria-pressed`,
  stored in `localStorage` `autopilot-theme`) and Feedback (`feedback.js` replaces `#feedback-slot`). At phone width
  the controls take their own full-width row. There is no user name yet (the state API has none).
- Tab icon (`favicon.svg`, D-089): the brand ring with a green dot inside, work that passed the gate. Two circles in
  the token colours (`--blue` ring, `--surface` centre, `--green` dot), the dark values under `prefers-color-scheme: dark`
  (an icon cannot follow the page's own theme switch). Change it together with `.brand-ring`.
- Tabs: 600 weight, `8px 14px 10px`, 3px blue underline on the current one, 2px line under the row, red count badge.

## Buttons

New code uses only the `.bt` family of `js/buttons.js` (see "One button system" below) and follows the one rule for
actions in [actions.md](actions.md). The classes `primary`, `outline`, `link`, `.lnk` and `.btn` on a bare `button` are
legacy: they still style the pages that have not moved yet (a test allowlist names them and may only shrink), and
are not an option for new code. Legacy base: 32px, radius 6, 600 13px, `--raised` with a `--line` border, blue border
on hover; `sm` is 26px (44px on touch). Focus: 2px blue outline, offset 2. Disabled: `--raised`, `--faint` text, no
opacity. `ghost` is gone.

## Shared components (`js/ui.js`, `js/dom.js`)

- Parts that may be missing (`cond ? h(...) : null`) go into an element through `put(el, ...)` of dom.js (imported as
  `fill` where `put` is the HTTP call), never through the browser's own `append`, `prepend`, `replaceChildren`,
  `before` or `after`: those print a null as the text "null". `NoNullTextInPagesTests` fails on such a call.
- `filterChip({ key, label, options: [{ value, text, count }], selected, allText, onChange })`: a 28px `.dd-btn`
  (uppercase `.dd-label` + value: All, one value, or "2 of 5"), `.set` when it narrows the list, and a 230px
  `.dd-menu` of checkboxes with mono counts; the first box is "all". Returns the element with `value()`,
  `choose(values)` and `update(options)`. One menu is open at a time; Escape or a click outside closes it.
  Put chips in a `.filters` row; "Running only" is a `.bt` toggle with `aria-pressed`.
- `sortHeader({ columns: [{ key, text, align: 'end', sortable }], sort: { key, dir }, onSort })`: the `.sort-head`
  row (raised, 11.5px 800 uppercase), `aria-sort` on each cell, ▲/▼ on the sorted one; a second click flips.
  The page sets `grid-template-columns` to match its rows. `setSort(sort)` redraws.
- `statusDot(state, label)` and `setDot(el, state)`: `.dot` 12px with `ok` (done), `now` (agent works, pulses
  1.6 s), `wait` (waits for you or failed, soft red ring), `human` (asks a person), `skip` (dashed), none (not
  reached). `setDot` flashes the dot once (`.flash`) only when the state really changes.
- `liveIndicator({ every, onRefresh })` (D-047): the 30px `.live` pill, beating dot, tick bar, 24px round refresh
  icon that spins while loading; a failed read shows a red dot and "Not updated since hh:mm:ss". It skips reads
  while the tab is hidden. `svgIcon(d, size)` makes the small stroke icons.
- Autopilot mode: `.apm` switch, `.apm-badge`, `.apm-banner` (the Pool page, wraps in a narrow column).
- Added with the Pipeline page (#571, D-055): `.bar` (a row above a list: `.stats` counts on the left, `b` for the
  number, `.hot` makes it red; the live indicator on the right), `.filters .search` (a label with an `svgIcon` and
  an input, pushed to the end of the filter row), `.shown` ("14 of 268", mono), `.panel` (the surface of a table,
  a list or a detail panel) and the `i` dot inside `.toggle-pill` (grey, green when pressed). The detail panel
  (`detailPanel` in `pipeline.js`, see `pipeline-page.md`) brings `.rp`, `.ptabs`, `.xbtn`, `.rp-head`, `h4.sec`,
  `.qa`/`.qopen`, `.facts`, `.costs` and `.slog`.

## Tests

`LookBaseTests` (components, header, fonts, buttons, column), `PaletteTests` (token values and contrast),
`LiveIndicatorTests`, `NavigationLayoutTests` (column, phone header), `NoNullTextInPagesTests` (no "null" text).

## One button system (task 646)

`js/buttons.js` and the `.bt` block at the end of `app.css`. 28px high (44px on touch), radius 6, 12px semibold, 14px icon
on the left. `btn({ label, kind: 'secondary' | 'primary' | 'text' | 'danger', icon, iconOnly, pressed, title, disabled })`:
primary (`.bt.p`, one per view), secondary (`.bt`), toggle (`aria-pressed`, the label never changes), text (`.bt.g`),
danger (`.bt.dz`, always asks to confirm), icon only (`.bt.i`, needs a tooltip and `aria-label`), disabled (45% opacity, the
reason in `title`). `segmented({ items, onPick })` / `.bt-seg` with `.bt-seg-item` and a muted count in `.bt-c` is the
segmented filter. Used on the Tasks and Pipeline toolbars, the bulk bar, the Automations page (D-088) and the Knowledge page
(D-092), the Inbox page (task 770) and the Pool page (task 771); other pages may follow. On the Inbox and Pool pages a
source test fails when an old class (`primary`, `outline`, `link`, `lnk`, `btn`, `sm`) comes back. On the Pool page the
header Run pool is `.bt` while a Resume now is shown, so Resume now stays the only `.bt.p`; queue rows have one `.bt`
(Put back, Triage or Re-triage). The old classes in the Buttons section above remain only on pages not moved yet.

## Step dots (task 646)

`js/stepdots.js`, `stepDots(card, job, { waitsFor })`: the one component for every list. Dots joined by a line, no numbers:
green done, blue ring running or waiting for its turn, amber waits (a person, a dependency, a usage limit), red failed,
hollow not reached. Every dot's tooltip is "Step · state"; a parked or dependent task's reason is the tooltip of the strip.
The step names come from the card's own dots (`PipelineSteps.Steps` on the server), never from a list in JS.

## Confirm dialogs (`ask` in `dom.js`)

The dialog opens with the focus on its confirm button (D-091), never on the first field of its body, so an optional
field (Most tasks in the Run pool dialog) does not look required and Enter confirms with the defaults. A `danger`
dialog opens on Cancel.
