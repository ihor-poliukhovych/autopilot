# ui-verify

Opens the Autopilot web UI in a headless browser and checks each key page in light and dark, at desktop and phone width.
It is a Node script with its own `package.json`. Nothing in the .NET solution refers to it; delete the folder to remove it.

## Run

Needs Node 20 or newer, .NET 10 and git.

```
cd tools/ui-verify
npm install
npm run install-browser   # once: downloads Chromium for Playwright
npm run verify            # check against the committed baselines
npm run verify:update     # write new baselines (same as: node verify.mjs --update-baselines)
```

A full run takes about 1.5 minutes. The screenshots land in `tools/ui-verify/out/` (ignored by git), named
`<page>.<viewport>.<theme>.png`. Set `UI_VERIFY_OUT` to write them elsewhere. The exit code is 1 when any check fails.

## Documentation screenshots

`capture-docs.mjs` recaptures `docs/images/readme-*.png` (README and docs/UI.md) from a UI that runs on a throwaway workspace with
`examples/library-catalogue` after a pool run. See the comment at the top of the script for the variables. It refuses ports 5291 and
5088 and stops when a page shows an e-mail address or a user-profile path.

## What it does

1. Builds the CLI in Release if it is not built yet.
2. Creates a throwaway workspace and a one-commit git repo in the temp folder (`ui-verify-run`, deleted at the end),
   registers a `demo` project and adds three demo tasks (one in the pool).
3. Starts `autopilot ui --port 0` against that workspace, so the port is free and never 5299.
   The live workspace in the user profile is never read or written.
4. For every page, viewport (desktop 1440x900, phone 390x844) and theme, it runs these checks:
   - **Screenshot and script errors.** Full page, after the layout stops changing. The footer build label is masked.
     A script error or the wrong theme fails the page.
   - **Visual diff.** Compared with `baselines/<page>.<viewport>.<theme>.png`. A pixel counts as different above a
     colour distance of 0.1; a page fails when more than 0.2% of its pixels differ or the size changed. A diff image
     is written to `out/diff/`. A missing baseline fails and says so.
   - **axe.** `@axe-core/playwright`; serious and critical violations fail unless listed in `axe-allowlist.json`.
   - **Keyboard focus walk.** Presses Tab through the page (at most 80 times). Each focused element must be visible and
     must look different from the same element unfocused (outline, ring or another style change). Focus must not fall to
     the page body and then continue at a new element, and a page must have at least one reachable element.
5. Stops the site and deletes the temp folder.

## Baselines

`baselines/` holds 24 PNGs (6 pages x 2 viewports x 2 themes), committed. Update them with `--update-baselines` after
an intended UI change and commit the new files.

Fonts and text rendering differ per OS (and per Chromium version), so the diff is meant for one machine: the baselines
were made on Windows 11. On another OS expect every page to differ; run `--update-baselines` there first and do not
commit that result.

## Known axe issues

Listed in `axe-allowlist.json` (rule, pages, reason), so the check passes today but still catches new problems.
Remove an entry when the issue is fixed.

| Rule | Pages | Cause |
|---|---|---|
| `color-contrast` (serious) | projects, task-detail, decisions | Status colours `.info` and `.ok` (light) and `.danger` (dark) are below 4.5:1 |
| `label-content-name-mismatch` (serious) | all six | The project switch button `.ps-btn` has `aria-label="Project"` but shows the project name |
| `aria-required-children` (critical) | tasks, task-detail | Task rows (`div[data-id]`) and the `.ptabs` tab list have an ARIA role without its required child roles |

None of these is an `app.css`-only fix, so they are left for their own task.

## The pages

The list and the viewports are in `pages.json`; edit it to change what is checked.

| Name | Route | Why |
|---|---|---|
| projects | `#/projects` | Home |
| tasks | `#/p/demo/tasks` | Main list |
| task-detail | `#/p/demo/tasks/1` | Detail |
| pool | `#/p/demo/pool` | The page the agent work is driven from |
| settings | `#/p/demo/settings` | Settings |
| decisions | `#/p/demo/decisions/0002-no-secrets-in-the-repo.md` | Decision records (three are seeded, one edited after the commit) |

The app has no login page (no sign-in on this computer), so the Pool page is the fifth key page instead.

## Not in CI

The Chromium download makes it too heavy for the CI job, so this is run by hand.
