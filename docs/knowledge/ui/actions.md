---
title: Actions on every page (one convention, extends D-087)
kind: rule
roles: [implementer, reviewer, spec]
summary: Link or button, which one is primary, where rare and dangerous actions go, which label to use
updated: 2026-12-07
---

# Actions on every page

One rule for every page, dialog and panel. It extends D-087 (the layout of the task and group panels is in
[panel-actions.md](panel-actions.md)) and builds on the `.bt` family of `js/buttons.js` (see [look-base.md](look-base.md)).

1. **A link (`<a>`) only goes somewhere** and its label starts with "Open" (↗ for a new tab). Task numbers, names and tabs are links as they are.
2. **Every action is a `<button class="bt…">`**: never an `<a>` that acts or is styled as a primary button, never `button.link`.
3. **At most one primary `.bt.p` per panel, page toolbar, card or dialog.** A second visible button only for two real choices.
4. **Rare actions go under a ⋯ menu**, with danger last after a divider.
5. **A destructive action is `.bt.dz` and asks to confirm.**
6. **The same action has the same label everywhere**, from one verb list: Start, Queue, Implement, Edit, Re-triage, Close task, Reopen, Run pool, Stop, and Open … for links.
7. **Nothing is hidden silently:** a disabled control or an empty state says why in one sentence ("No changes to save.").

## Which button

- Only the `.bt` family: every button comes from `btn()` / `segmented()` in `js/buttons.js`. The old classes `link`,
  `lnk`, `outline`, `primary` and `btn` are not used in new code.
- `.bt.g` only for in-place view changes: Show all, Why?, Add a note, Undo, Reset to default.
- Edit is a `.bt.i` pencil beside the text it edits (with a tooltip and `aria-label`).

## The guard

`OldButtonClassGuardTests` scans `src/Autopilot.Web/wwwroot/js` and fails when a file creates a button or an anchor
with `link`, `lnk`, `outline`, `primary` or `btn` and is not on its allowlist. It also fails when a file on the
allowlist no longer uses an old class. The allowlist holds today's files and may only shrink: when you migrate a file,
remove it from the list in the same change. Never add a file.
