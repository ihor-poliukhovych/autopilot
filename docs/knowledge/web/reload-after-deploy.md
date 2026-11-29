---
title: An open page reloads after a deploy
kind: feature
tags: [web, deploy, cache]
status: current
updated: 2026-11-29
sources: [567]
roles: [implementer]
---
# An open page reloads after a deploy

The web UI is a single-page app: moving between pages changes only the address after `#`, so a tab keeps the modules
it loaded first. `/api/state` returns `build`, a hash of the page files compiled into the program (D-043).
`wwwroot/js/build.js` compares it with the build the page started with every minute and when the tab becomes visible.
After a deploy the page shows a "Reload now" banner and reloads at the next page change. Every page file is served with
`Cache-Control: no-cache` and an ETag, so a reload asks the server and gets a 304 when nothing changed.
