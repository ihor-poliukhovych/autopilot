# UI design tokens

Source of truth: the token blocks at the top of `src/Autopilot.Web/wwwroot/app.css`
(`:root` for light, `@media (prefers-color-scheme: dark)` and `:root[data-theme="dark"]` for dark).
`tests/Autopilot.Web.Tests/PaletteTests.cs` checks the values, the contrast and that every `var(--x)` resolves.

The look follows the redesign (D-050): its colour tokens, Overpass and Overpass Mono, tight spacing.
The shared classes built on these tokens are listed in `docs/knowledge/ui/look-base.md`.

## Colour

| Token | Dark | Light | Use |
|---|---|---|---|
| `--page` | `#1e1e1e` | `#faf9f8` | page background |
| `--surface` | `#252423` | `#ffffff` | cards, panels, inputs; text on a blue or violet fill |
| `--raised` | `#2d2c2b` | `#f3f2f1` | secondary buttons, table heads, hover |
| `--log` | `#1b1a19` | `#f3f2f1` | code and log blocks |
| `--line` / `--line-soft` | `#3b3a39` / `#323130` | `#e1dfdd` / `#edebe9` | borders / row separators |
| `--text` | `#f3f2f1` | `#201f1e` | body text |
| `--muted` | `#c8c6c4` | `#605e5c` | labels, secondary text |
| `--faint` | `#a19f9d` | `#6f6d6b` | the quietest text, disabled text |
| `--blue` / `--blue-hover` | `#4fa3e3` / `#72b6ea` | `#0078d4` / `#106ebe` | primary fill, focus ring, borders |
| `--link` | `#4fa3e3` | `#0062ad` | links and link-like actions (blue text) |
| `--green` | `#54b054` | `#107c10` | done, agent works |
| `--amber` / `--amber-text` | `#f1a940` / `#f1a940` | `#c87d0a` / `#8a5300` | asks a person (fill / text) |
| `--red` | `#e05a52` | `#c4314b` | waits for you, failed, the Inbox count |
| `--violet` | `#b4a0e5` | `#8764b8` | Autopilot mode only |
| `--unlit`, `--track` | `#605e5c` | `#c8c6c4` | step not reached, switch track, strong border |
| `--q-bg` | `#3a3226` | `#fdf3e1` | the open question card |
| `--sel` | `rgba(79,163,227,.10)` | `rgba(0,120,212,.08)` | selected row, a filter chip that is set |
| `--blue-soft`, `--green-soft`, `--amber-soft`, `--red-soft` | mixed | mixed | badge and banner tints (`color-mix` of the colour) |
| `--shadow` / `--pop` | | | card hairline shadow / dropdown and dialog shadow |

All values are the design's reference values, except light `--faint`: the reference has `#8a8886` (3.5:1 on white, fails AA), we use
`#6f6d6b`. `--blue-hover`, `--q-bg` and `--sel` are added by the design.

Fonts: `--sans` is `Sep, Overpass, "Segoe UI", system-ui, sans-serif`; `--mono` is `"Overpass Mono", Consolas, ...`.
`Sep` is a small face (U+0060, U+00A8, U+00B4 and U+00B7 from Segoe UI or Arial): Overpass draws these with zero width, so
"Implement · Gate" would collapse. Every proportional stack starts with `Sep`; write `var(--sans)`, not a new stack.

## Spacing

Scale: `--sp-2` 2px, `--sp-4` 4px, `--sp-6` 6px, `--sp-8` 8px, `--sp-10` 10px, `--sp-12` 12px, `--sp-16` 16px, `--sp-20` 20px.

Old names stay: `--s1` = 4px, `--s2` = 8px, `--s3` = 12px, `--s4` = 16px, `--s5` = 20px, `--s6` = 32px.

`--gutter` 10px (gap between panels). `--left-col` 340px (left column of the two-column pages).

## Radius

`--radius-panel` 8px (cards, panels), `--radius-control` 6px (buttons, inputs).
Old names: `--radius` = panel, `--radius-sm` = control, `--radius-pill` 999px.

## Type

| Token | Value | Note |
|---|---|---|
| `--fs-body` | 13px | compact rows and lists; `--fs-md` follows it. The page body is 14px (`body`) |
| `--fs-label` | 10.5px | caps labels (table heads); `--fs-xs` follows it |
| `--fs-sm` | 12px | |
| `--fs-lg` | 15px | |
| `--fs-xl` | 20px | |
| `--fs-stat` | 24px | |

## Sizes

| Token | Desktop | Touch / phone | Applied to |
|---|---|---|---|
| `--h-control` | 32px | 44px | buttons, inputs, selects, range |
| `--h-row-control` | 24px | 44px | `button.sm` inside rows |
| `--h-hit` | 32px | 44px | hit area of `button.sm` (invisible `::after`) |
| `--h-chip` | 28px | 32px | page chips that need a touch size (the header `.chip` is 26px) |
| `--h-topbar` | 40px | 44px | `.topbar` |
| `--h-tab` | 34px | 44px | `.tabs a` |
| `--h-touch` | 44px | 44px | the minimum touch target |

## Touch rules

`@media (pointer: coarse), (max-width: 640px)` (either a coarse pointer or a phone width) sets
`--fs-body` to 14px and raises `--h-control`, `--h-row-control`, `--h-hit`, `--h-topbar` and `--h-tab` to 44px
(`--h-chip` to 32px). Controls therefore keep a 44px minimum height there.

The query is an OR on purpose: a coarse pointer on a wide tablet and a narrow window with a mouse both
need the 44px targets and the 14px body. An AND would leave tablets on the compact desktop sizes.
A test pins the exact query string.

`--gutter` (10px) is the gap between panels and columns (`.app-layout`, `.split`, `.pool-main`,
`.pool-right`, `.pool-live`). `.check-row` and `.icon-btn` use `--h-control` (44px on touch).

## Contrast (WCAG 2.x, AA needs 4.5:1)

| Text | Dark on `--page` / `--surface` / `--raised` | Light on `--page` / `--surface` / `--raised` |
|---|---|---|
| `--text` | 14.91 / 13.86 / 12.47 | 15.65 / 16.46 / 14.72 |
| `--muted` | 9.79 / 9.10 / 8.18 | 6.14 / 6.46 / 5.77 |
| `--faint` | 6.32 / 5.87 / 5.28 | 4.90 / 5.15 / 4.61 |
| `--link` | 6.10 / 5.67 / 5.10 | 5.96 / 6.27 / 5.61 |
| `--green` | 6.12 / 5.69 / 5.12 | 5.10 / 5.37 / 4.80 |
| `--amber-text` | 8.33 / 7.74 / 6.96 | 6.02 / 6.33 / 5.66 |
| `--red` | 4.57 / 4.25 / 3.82 | 5.14 / 5.40 / 4.83 |

Fills: `--surface` on `--blue` 5.67 dark, 4.53 light; on `--violet` 6.71 / 4.62; on `--red` 4.25 / 5.40.
Light `--blue` as text is 4.31:1 on `--page`, so blue text uses `--link`. Dark `--red` is the reference value and stays
under 4.5:1 on `--surface`; red text is used bold or next to an icon, and the Inbox count is 11px 800.
`PaletteTests` checks the text rows above (except `--red`) and the two fills.
