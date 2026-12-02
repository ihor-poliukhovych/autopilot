# The Spec step

The Spec step sits between Qualify (triage) and Implement. It writes a task out so that the implementer does not guess, and for a UI task it makes the mockup. Autopilot answers its own open questions here; nothing waits for the owner.

## What it does

- Writes the requirements of the task.
- Decides every open question itself and records it as a question and an answer under "Decided by Autopilot". A decision about money, security, deleting data or a public promise is written with the safest option and marked for a person to check.
- For a UI task adds the UX and UI requirements and writes a self-contained HTML mockup (light and dark, desktop and 375px) at `docs/design/task-<N>-mockup.html`, using the classes and tokens of `app.css` (`docs/ui-tokens.md`).

The output goes into the task description under `## Spec` with the parts Requirements, UX and UI, Mockup (a link to the file) and Decided by Autopilot. The Spec section is not part of the text triage hashes, so writing it does not make the stored triage stale. The Spec tab of the task panel shows the section and has an **Add to the pool** button (the same pool request as the task list).

## The mockup commit

The Spec agent may write only that one file; any other change it makes is reverted and fails the step. The harness validates the file (one HTML page, at most 300 KB, nothing loaded from another address) and commits it as the first commit of the task's branch, before any test or code. No screenshot is made and nothing is stored under `.autopilot/`.

## Which tasks

A UI task is found by one rule in the project settings, never by the text of a task:

```json
"spec": {
  "enabled": true,
  "uiPaths": ["src/Autopilot.Web/wwwroot/**", "**/app.css"],
  "uiWords": ["ui", "design", "page", "banner", "dialog", "wizard", "form", "screen"]
}
```

A task is a UI task when its `Paths:` line touches `uiPaths`, or its title or labels hold one of `uiWords` as a whole word. A project with no UI sets `enabled` to false. The step also runs for any task with the label `spec`.

A UI task counts as having a mockup when it has an image in the description, a link to an `.html` file under `docs/` inside a `## Spec` or `## Mockup` section, or the label `mockup:none-needed`. A claim anywhere else in the text counts for nothing. **The pool never runs Implement on a UI task without one**: the Spec step runs first, and a UI task still without a mockup after it stops with an error instead of being built blind.

## Not done here

Mockup generation by a headless browser and stored screenshots, the Inbox approval question and the "mockup not reviewed" mark were left out on purpose: the person reads the Spec tab later.
