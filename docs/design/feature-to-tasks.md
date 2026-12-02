# Feature to tasks

Plan for task 630. A person types one feature description. Autopilot splits it into a group of tasks with acceptance tests, writes each task out (the Spec step, with a mockup for any screen) and the pool builds the group. This file is the plan only: no code is built from it until a person approves it and the mockup.

Mockup of the entry screen: [feature-to-tasks-mockup.html](feature-to-tasks-mockup.html). The Spec step it relies on: [spec-step-mockup.html](spec-step-mockup.html) and [../SPEC.md](../SPEC.md).

## Steps

1. **Feature text.** One box on the Tasks page (or one command). Nothing is created.
2. **Propose.** An agent reads the code and proposes a group: a name, ordered child tasks, each with a short story, the paths it expects to change and acceptance tests (AT).
3. **Review the proposal.** The person edits, reorders or drops rows. Create makes the group and the tasks. Nothing starts yet.
4. **Qualify.** Triage marks each task agent-ready or asks one question.
5. **Spec.** For each task the Spec step writes the requirements, decides open questions itself (recorded as "Decided by Autopilot") and, for a UI task, adds UX and UI requirements and a mockup file as the first commit of the task's branch.
6. **Add to the pool.** A button on the group (and on each task). The person reads the Spec tab first if they want to; there is no approval gate.
7. **Implement, review, merge.** The pool works the tasks in order, in slices where triage planned slices, with review and the gate.
8. **Progress.** The group row shows how many tasks are done, and each task shows its step.

## What exists today

| Step | In Autopilot |
| --- | --- |
| Split | `SplitProposer` asks an agent for child tasks of one task, and `TaskSplit` creates them with a `Paths:` line. It starts from an existing task, not from feature text. |
| Groups | Tasks have a parent group; the Tasks list draws group rows with a count and a progress bar; `TaskGrouping` groups by scope. |
| Qualify | Triage (agent-ready or needs-human) with acceptance criteria, risk, write paths and optional slices. |
| Spec | The Spec step (this change): UI task detection, mockup as the first commit, the "## Spec" section in the task, the Spec tab. |
| Mockup-first rule | A UI task never reaches Implement without a mockup link, an image or the label `mockup:none-needed`. |
| Slices | Triage can plan slices; the implementer works one slice at a time with a check after each. |
| Review and gate | Reviewer rounds, the gate (build, tests, security detectors), draft pull request. |
| Pool | Queue, concurrency, retries, parking, the Inbox for questions. |

## What is missing

- A way to start from feature text: today a split starts from a task that already exists.
- A proposal that carries acceptance tests per child and the order between children (`depends-on:N` labels exist and can hold the order).
- A review screen for the proposal before anything is created (the mockup).
- A group-level "Add to the pool" that queues the children in order.
- A group progress line that shows the step of each child (the Pipeline strip exists per task).
- Rules for a proposal that is too large or too vague (ask one question instead of guessing).

## Smallest first slice

Tracer bullet, one path end to end with no new screen: a command `autopilot feature "<text>"` that calls the existing split proposer on a new parent task made from the text, shows the proposed children with their acceptance tests in the terminal, and on `--create` makes the group and the children with `depends-on:N` labels. Each child then goes through Qualify and Spec like any task. It proves the split quality and the group shape before any screen is built. The screen in the mockup is the second slice; the group-level pool button is the third.

## Open questions for the owner

1. Where does the person start: a box on the Tasks page, a command, or both? The mockup shows the box.
2. Should Create also add the group to the pool, or is the separate button right? The plan assumes the separate button.
3. How many children are too many for one feature (a limit that asks the person to narrow the feature)?
4. Should a non-UI task run the Spec step too (requirements and decisions, no mockup)? Today only a UI task, or a task with the label `spec`, does.
5. Where do proposals that the person drops go: deleted, or kept as notes on the group?
