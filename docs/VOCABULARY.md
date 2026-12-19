# Vocabulary

The words Autopilot uses, and the words it plans to use. `Available` means you can use it now: the `Today`
column names the command or UI label. `Planned` means it does not exist yet: it is not a command, a mode or an
alias of anything, even when something today sounds close.

## Commands

| Word | Meaning (one sentence) | Today | Status |
|---|---|---|---|
| ship | Take a task all the way to a change that a person can merge. | — | Planned |
| steward | Look after open work and move it forward. | — | Planned |
| review | Have a change read and judged. | — | Planned |
| park | Set a task aside to wait for a person. | — | Planned |
| approve | Record that a person accepts a change. | — | Planned |
| observe | Watch what would happen without changing anything. | — | Planned |
| inbox list | List what waits for you. | — | Planned |
| policy explain | Say which rules apply to an action and why. | — | Planned |
| init | Create `.autopilot/` in a project. | `autopilot init` | Available |
| doctor | Check the tools, the project and the settings. | `autopilot doctor` | Available |
| triage | Sort work items into agent-ready and needs-human. | `autopilot triage` | Available |
| publish | Publish the local draft of a task through the current publisher. | `autopilot publish` | Available |
| investigate | Answer a task that is a question by reading, without changing anything. | `autopilot investigate` | Available |
| implement | Implement one agent-ready item up to a draft behind the merge gate. | `autopilot implement` | Available |
| run | Triage every open item, then implement the agent-ready ones. | `autopilot run` | Available |
| eval | Run the eval cases and write a report. | `autopilot eval` | Available |
| project | Register and manage projects in the workspace. | `autopilot project` | Available |
| workspace | Look at the local git history of the project settings and restore an older version. | `autopilot workspace` | Available |
| inbox | Act on Inbox questions: dismiss, restore, retriage. | `autopilot inbox` | Available |
| adr | Hand out the next number for an ADR or a decision. | `autopilot adr` | Available |
| ado | Work with Azure DevOps. | `autopilot ado` | Available |
| task | Write and manage a project's tasks. | `autopilot task` | Available |
| intake | Take in work from outside, reading only. | `autopilot intake` | Available |
| ui | Run the local web UI. | `autopilot ui` | Available |
| kb | Work with the project knowledge base. | `autopilot kb` | Available |
| models | Show the model and effort of each role. | `autopilot models` | Available |
| sign-in | The Claude Code sign-ins of the workspace, each with its own config folder. | `autopilot sign-in` | Available |
| agent-user | Plan the access rules of a separate local Windows user for agents; prints them and changes nothing. | `autopilot agent-user` | Available |
| notify | Test notifications to outside tools. | `autopilot notify` | Available |
| feedback | Prepare and send a feedback or error report. | `autopilot feedback` | Available |
| sync | Show the outbound sync of task events. | `autopilot sync` | Available |
| pipelines | List and show the pipeline strategies. | `autopilot pipelines` | Available |
| update | Update Autopilot itself. | `autopilot update` | Available |
| list | List the open work items with their state. | `autopilot list` | Available |
| pool | Manage and run the queue of work items for the agent. | `autopilot pool` | Available |
| job | Manage background implement jobs. | `autopilot job` | Available |
| schedule | Run the pool or a prompt on a timer. | `autopilot schedule` | Available |
| runs | List the implement runs and their verdicts. | `autopilot runs` | Available |
| stats | Show how often the gate and the person agreed. | `autopilot stats` | Available |
| decide | Record whether a person merged or rejected a run's draft. | `autopilot decide` | Available |
| hook | Answer the hooks an agent run calls (internal, hidden from help). | `autopilot hook` | Available |
| mcp | Serve the MCP servers an agent run starts. | `autopilot mcp` | Available |

## Modes

| Word | Meaning (one sentence) | Today | Status |
|---|---|---|---|
| Observe | Autopilot only watches and reports. | — · task 205 | Planned |
| Suggest | Autopilot proposes an action and a person carries it out. | — · task 205 | Planned |
| Act | Autopilot carries out the action within its rules. | — · task 205 | Planned |

## Stages

| Word | Meaning (one sentence) | Today | Status |
|---|---|---|---|
| Review | The change is read and findings are written. | — · task 201 · task 203 | Planned |
| Fix | The findings are worked on. | — · task 201 · task 203 | Planned |
| Approve | The change is accepted. | — · task 201 · task 203 | Planned |

## Roles

| Word | Meaning (one sentence) | Today | Status |
|---|---|---|---|
| Triager | The agent that decides whether a task is ready for an agent. | role `triage` in `autopilot models show` | Available |
| Builder | The agent that writes the code and tests. | role `implementer` in `autopilot models show` | Available |
| Reviewer | The agent that reads the change and gives a verdict. | role `reviewer` in `autopilot models show` | Available |
| Steward | The agent that looks after open work. | — | Planned |
| Judge | The agent that settles a disagreement or compares results. | — | Planned |
| Pool master | The agent that answers questions and makes decisions for the pool. | `autopilot pool decisions` | Available |

## Review depth

| Word | Meaning (one sentence) | Today | Status |
|---|---|---|---|
| Quick | A short review for a small change with little risk. | — · task 186 | Planned |
| Standard | The usual review. | — · task 186 | Planned |
| Deep | A more thorough review for a change with high risk. | — · task 186 | Planned |

## Stepper stages and sub-steps

The Pipeline stepper draws only what the project's pipeline runs; a stage or a sub-step that is not run is not drawn at all.
Spec shows for a UI task when `spec.enabled` is on. Verify shows only with `verify.environments` (for example `["dev"]`), and lists
only those environments; a project with none has no Verify and its Done does not wait for one. The step lights come from the
task's whole history (stored steps, pool events, earlier runs), not from the last run alone.

| Stage | Sub-steps (names as shown) |
|---|---|
| Triage | None: the step itself carries the who badge of the triage run. |
| Build | Round 1: Red test, Fix, Green test (the `full` pipeline; Code when there is no Red test, or in `simple`); later rounds: Fix, Green test. Setup only with `commands.setup`; Goal check and Conflicts only when they ran. Review closes it: one "Review" chip, or groups "Round N" when it ran more than once; "2nd opinion" only when it ran. |
| Gate | Builds, Tests pass, Scope, Security (`full` only: the security detectors, ADR 0152), Evidence: the rule families of [GATE.md](GATE.md). A gate that is running, stopped or failed shows its checks, or one "Gate" row when no check explains it. |
| Merge | For a single task: the pull request ("PR <id>"), PR review (a person), Merged. For a task the pool merges: Pool branch, Recheck (`full` only: the build and test of the merge result; failed when that check undid the merge), Merged. "Review guide" shows when that step ran. A task closed with no provable merge says "Closed" and its steps that did not run are skipped. |
| Verify | Dev and Prod, only the configured environments. |

## Places

| Word | Meaning (one sentence) | Today | Status |
|---|---|---|---|
| Pipeline | Where you follow each task through its steps. | UI tab | Available |
| Inbox | Where you find what waits for you. | UI tab | Available |
| Actions | Where you find the things you can do. | — | Planned |
| Automations | Where prompts run on a timer or an event. | UI tab | Available |
| Agents | Where you see the agents and what they do. | — | Planned |
| Insights | Where you see how the work is going over time. | — · task 197 | Planned |
| Pool | Where the queue of work for the agents is run. | UI tab | Available |
| Releases | Where a project's releases and their branches are set. | UI section Releases in Settings | Available |
| Tasks | Where you write and manage tasks. | UI tab | Available |
| Knowledge | Where you read the knowledge base and its proposals. | UI tab | Available |
| Decisions | The group of the Knowledge page where you read, write, supersede and delete the architecture decision records. | UI group | Available |
| Settings | Where you change a project's settings. | UI tab | Available |

## States

| Word | Meaning (one sentence) | Today | Status |
|---|---|---|---|
| Parked | The task is set aside and not worked on, usually because it needs a person. | UI label Parked | Available |
| Ready to merge | The change waits for a person to merge it, and it is never merged automatically. | — | Planned |
| Shipped | The change was merged by a person. | — | Planned |

## Current names

Each current name and the glossary word it belongs to.

| Word | Meaning (one sentence) | Today | Status |
|---|---|---|---|
| init | The command keeps its name. | `autopilot init` | Available |
| doctor | The command keeps its name. | `autopilot doctor` | Available |
| triage | The command keeps its name. | `autopilot triage` | Available |
| publish | The command keeps its name. | `autopilot publish` | Available |
| investigate | The command keeps its name. | `autopilot investigate` | Available |
| implement | The command keeps its name and is not the same as `ship`. | `autopilot implement` | Available |
| run | The command keeps its name and is not the same as `ship`. | `autopilot run` | Available |
| eval | The command keeps its name. | `autopilot eval` | Available |
| project | The command keeps its name. | `autopilot project` | Available |
| workspace | The command keeps its name. | `autopilot workspace` | Available |
| inbox | The command keeps its name. | `autopilot inbox` | Available |
| adr | The command keeps its name. | `autopilot adr` | Available |
| ado | The command keeps its name. | `autopilot ado` | Available |
| agent-user | The command keeps its name. | `autopilot agent-user` | Available |
| task | The command keeps its name. | `autopilot task` | Available |
| intake | The command keeps its name. | `autopilot intake` | Available |
| ui | The command keeps its name. | `autopilot ui` | Available |
| kb | The command keeps its name. | `autopilot kb` | Available |
| models | The command keeps its name. | `autopilot models` | Available |
| sign-in | The command keeps its name. | `autopilot sign-in` | Available |
| notify | The command keeps its name. | `autopilot notify` | Available |
| feedback | The command keeps its name. | `autopilot feedback` | Available |
| sync | The command keeps its name. | `autopilot sync` | Available |
| pipelines | The command keeps its name. | `autopilot pipelines` | Available |
| update | The command keeps its name. | `autopilot update` | Available |
| list | The command keeps its name. | `autopilot list` | Available |
| pool | The command keeps its name. | `autopilot pool` | Available |
| job | The command keeps its name. | `autopilot job` | Available |
| schedule | The command keeps its name. | `autopilot schedule` | Available |
| runs | The command keeps its name. | `autopilot runs` | Available |
| stats | The command keeps its name. | `autopilot stats` | Available |
| decide | The command keeps its name and is not the same as `approve`. | `autopilot decide` | Available |
| hook | The command keeps its name. | `autopilot hook` | Available |
| mcp | The command keeps its name. | `autopilot mcp` | Available |
| Inbox | The tab keeps its name. | UI tab Inbox | Available |
| Tasks | The tab keeps its name. | UI tab Tasks | Available |
| Pipeline | The tab keeps its name. | UI tab Pipeline | Available |
| Pool | The tab keeps its name. | UI tab Pool | Available |
| Automations | The tab keeps its name. | UI tab Automations | Available |
| Knowledge | The tab keeps its name. | UI tab Knowledge | Available |
| Decisions | The tab became a group of the Knowledge page. | UI group Decisions | Available |
| Settings | The tab keeps its name. | UI tab Settings | Available |
| Triager | The role is called triage today. | `triage` role | Available |
| Builder | The role is called implementer today. | `implementer` role | Available |
| Reviewer | The role keeps its name. | `reviewer` role | Available |
| Pool master | The role keeps its name. | pool master | Available |
