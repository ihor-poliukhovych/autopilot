# Overview

The parts of Autopilot at a glance: the steps of a task, the pages of the web UI, the models of each role and the layout of the repository. The short version is in the [README](../README.md).

## From a task to a merged change

Every task moves through the same steps, shown as the dots of the **Pipeline** page:

| Step | What happens |
|---|---|
| **Triage** | The task exists: written in the UI, with `autopilot task add`, or imported from Azure DevOps. Triage says `agent-ready` (with acceptance tests and a risk level, a big task gets a plan of vertical slices) or `needs-human` with a question. |
| **Spec** | The Spec step writes the requirements and, for a UI task, a mockup. |
| **Build** | The implementer works in its own worktree, one slice at a time. A second agent with read-only tools then reviews the change (up to two review rounds in the default pipeline). |
| **Gate** | Code, not an agent: it builds and tests clean checkouts, counts the tests and checks the rules, and a pull request is published. A failed gate gets one fix round on the same branch. |
| **Merge** | A task that passed the gate is merged into the integration branch and pushed automatically, without a person; the merge into the base branch is done only by a person (`autopilot pool integration merge` is bound to the commit they reviewed). `autopilot doctor` warns when the GitHub base branch has no rule that requires an approving review. |
| **Verify** | Two sub-steps, dev and prod: a person (or a check you wire in) marks the released change `verified:dev` and then `verified:prod` on its task; the dots follow those labels. |
| **Done** | The task closes. |

![From a task to a merged change: sources feed Intake, Build, Gate, Merge and Done; a person decides at Intake and Merge](images/readme-flow.svg)

## The pages

`autopilot ui` opens a page on your own computer (127.0.0.1 only, no sign-in).

| Page | What it is for |
|---|---|
| **Inbox** | What waits for you: questions, parked tasks, a pause, and what the pool master answered. |
| **Tasks** | Write, triage and label tasks; the acceptance tests and the Spec of each. |
| **Pipeline** | Every task as dots through the steps above; click one for its stepper, cost and log. |
| **Pool** | The queue, what runs now, whom each task waits for, events and the settings in effect. Run, pause and resume. |
| **Automations** | Prompts that run on a timer, once or on an event, as headless agents in the repository folder; import of the Claude app's scheduled tasks. |
| **Knowledge** | The project knowledge base the agents read, and the changes they propose. |
| **Settings** | Models, pool, Autopilot mode, notifications, the Claude Code account. |

## Autopilot mode

**Autopilot mode** is the switch in the header. When it is on, the pool master answers the questions
that normally wait for a person, except the categories in `pool.master.stayHuman` (default: secrets,
paid). Each answer is listed with Undo. Merging always stays with a person.

It also reviews a question as soon as it arrives in the Inbox (while the web page runs), tasks labelled
`person` included, closes "already done" questions whose cited commit and tests are on the base branch, and
leaves a question to you only by rule. The Inbox counts per week what it answered and what it left, by reason
([ADR 0207](adr/0207-in-autopilot-mode-the-master-reviews-questions-on-arrival-and-defers-only-by-rule.md)).

## Models per role

Defaults from `src/Autopilot.Core/Prompts/models.json`, all at medium effort. Change them per project,
per pool or per task (`autopilot models show` prints what each role resolved to and why).

| Role | Default model |
|---|---|
| Triage | Opus 5.5 |
| Pool master | Opus 5.5 |
| Implementer | Sonnet 5.5 |
| Reviewer | Sonnet 5.5 |

## Repository

| Path | What |
|---|---|
| `src/Autopilot.Cli` | the `autopilot` dotnet tool |
| `src/Autopilot.Core` | pipeline, merge gate, tool policy, config, local modules, evals |
| `src/Autopilot.ClaudeCode` | the Claude Code runner and the PreToolUse hook |
| `src/Autopilot.AzureDevOps` | work items, triage tags and comments, draft pull requests, doctor checks |
| `src/Autopilot.Web` | the local web UI (`autopilot ui`): minimal API and static pages |
| `src/Autopilot.Diagnostics` | read-only MCP server over JSON Lines logs |
| `tests/` | unit and integration tests for each project |
| `examples/library-catalogue` | a small .NET API with seeded defects, tasks, telemetry and eval cases |
| `docs/` | design, gate rules, evals, setup guides, roadmap |

Design and decisions: [DESIGN.md](../DESIGN.md), [DECISIONS.md](../DECISIONS.md).
Rules for building roles, prompts and skills (code first, the model only for judgement):
[RULES.md](RULES.md).
What comes next: [ROADMAP.md](ROADMAP.md).
