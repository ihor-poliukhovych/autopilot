# ui-verify

Opens the Autopilot web UI in a headless browser and saves one screenshot of each key page in light and dark.
It is a Node script with its own `package.json`. Nothing in the .NET solution refers to it; delete the folder to remove it.

## Run

Needs Node 20 or newer, .NET 10 and git.

```
cd tools/ui-verify
npm install
npm run install-browser   # once: downloads Chromium for Playwright
npm run verify
```

The screenshots land in `tools/ui-verify/out/` (ignored by git), named `<page>.<theme>.png`.
Set `UI_VERIFY_OUT` to write them elsewhere. The exit code is 1 when a page throws a script error or does not show
the theme it was asked for.

## What it does

1. Builds the CLI in Release if it is not built yet.
2. Creates a throwaway workspace and a one-commit git repo in the temp folder, registers a `demo` project and adds
   three demo tasks (one in the pool).
3. Starts `autopilot ui --port 0` against that workspace, so the port is free and never 5299.
   The live workspace in the user profile is never read or written.
4. Takes a full-page screenshot of every page in `pages.json` at 1440x900, once per theme.
5. Stops the site and deletes the temp folder.

## The pages

The list is `pages.json`; edit it to change what is checked.

| Name | Route | Why |
|---|---|---|
| projects | `#/projects` | Home |
| tasks | `#/p/demo/tasks` | Main list |
| task-detail | `#/p/demo/tasks/1` | Detail |
| pool | `#/p/demo/pool` | The page the agent work is driven from |
| settings | `#/p/demo/settings` | Settings |

The app has no login page (no sign-in on this computer), so the Pool page is the fifth key page instead.

## Left out (later steps)

- Accessibility check with axe.
- Keyboard focus walk.
- Visual diff against committed baselines (the screenshots are not committed yet).
- Phone width.
- Running it in CI.
