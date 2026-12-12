# 0159. A UI task publishes before and after proof

## Status

accepted

## Date

2026-12-12

## Context

A person reviews a draft without running it. For a task that changes a page of the local UI (ADR 0019) the draft held no picture of the page, so the reviewer had to start the UI to see the change. For a change nobody sees in a page (speed, output) there was no measured number either. The project already keeps images of task descriptions in one store (`TaskAttachments`: type and size checked, name made from the content) and already uses headless Edge and Playwright by hand (`tools/ui-verify`).

## Decision

For a UI task (the Spec rule, `UiTaskDetector`) the implementer prompt asks for a screenshot of the page before and after the change, taken with a headless browser the machine already has. Any task may give a measured before and after pair. The answer carries it in an optional `proof` object; it is part of the self-review and of the evidence.

The publisher stores each image with the task, in the `proof` folder of its run folder, through `TaskAttachments` (no second store, no new dependency), and lists the files in a "Proof" section of `PULL_REQUEST.md` after "Review rounds". A UI task always gets the section: with no proof it says "Proof not available" and the reason, and the task is not blocked. A task that is not a UI task and gave no proof has no section. No video.

## Consequences

Good: the reviewer sees the change in the draft. A machine without a browser still publishes.

Bad: the proof is the agent's word until a person looks at it; a file the agent names that is missing or not an image is listed as not stored. A fix round must repeat the proof in its new self-review. The prompt grows by one paragraph on UI tasks only.

## Alternatives considered

A recorder or video: more tooling and size than a still image; left out on purpose. A new capture step run by the harness: needs a browser and a started UI in every run, and would be a second capture place. The per-project attachments folder of the workspace: it is the place for what a person adds to the task text; proof belongs to a run, so it lives in the run folder, with the same store class.
