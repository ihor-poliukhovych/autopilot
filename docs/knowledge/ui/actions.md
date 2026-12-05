---
title: Actions on every page (one convention, extends D-087)
kind: rule
---

# Actions on every page

One rule for every page, dialog and panel. It extends D-087 (the layout of the task and group panels is in
[panel-actions.md](panel-actions.md)) and builds on the `.bt` family of `js/buttons.js` (see [look-base.md](look-base.md)).

1. **Only the `.bt` family.** Every button comes from `btn()` / `segmented()` in `js/buttons.js`. The old classes
   `link`, `lnk`, `outline`, `primary` and `btn` are not used in new code.
2. **`<a>` only navigates.** An anchor says "Open …" (↗ for a new tab). Every action is a `<button class="bt…">`:
   never `button.link` for an action, never an `<a>` styled as a primary button.
3. **At most one `.bt.p` per area** (page toolbar, panel bar, card, dialog). A second visible button only for two real
   choices. The rest goes under a ⋯ menu, with danger last.
4. **Danger is `.bt.dz` and asks to confirm.**
5. **`.bt.g` only for in-place view changes:** Show all, Why?, Add a note, Undo.
6. **Edit is a `.bt.i` pencil** beside the text it edits (with a tooltip and `aria-label`).
7. **One verb list:** Start, Queue, Re-triage, Close task, Reopen, Run pool, Stop, Edit. Do not invent synonyms.

## The guard

`OldButtonClassGuardTests` scans `src/Autopilot.Web/wwwroot/js` and fails when a file creates a button or an anchor
with `link`, `lnk`, `outline`, `primary` or `btn` and is not on its allowlist. It also fails when a file on the
allowlist no longer uses an old class. The allowlist holds today's files and may only shrink: when you migrate a file,
remove it from the list in the same change. Never add a file.
