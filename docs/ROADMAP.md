# Roadmap

What is built, what is being built, and what is planned. Written from the code on `main`.
A test (`DocsRoadmapTests`) keeps it honest: every item under **In progress** and **Next** names a
GitHub issue (`#123`), so nothing is listed as planned without a place where it is tracked. Ideas that
have no issue yet go under **Ideas (no issue yet)**; the test skips that heading. When an item ships,
move it to **Done** in the same pull request.

## Done

- **Project data outside the repository** (D-012): per-user workspace, SQLite registry, `--project`.
- **Task pool and background runs** (D-013): the pool, detached jobs, run history, schedules, the budget,
  up to four agents at once, usage-limit pauses, stop controls (pause the pool, pause now, stop one job or
  one slot) and restart recovery. See [POOL.md](POOL.md).
- **Local web UI** (D-016): projects, tasks, pool, runs, questions for a person, settings, the system diff
  page with line comments. See [UI.md](UI.md).
- **Project analysis and the setup wizard** (D-017).
- **Tasks inside Autopilot** (D-014): local tasks with comments and history; trackers sync through
  `IWorkItemTracker` ([TRACKERS.md](TRACKERS.md), [SYNC.md](SYNC.md)).
- **Azure DevOps** (D-015): preview, write-back, draft pull requests, connection checks, and a scheduled
  intake that imports and triages work items ([AZURE-DEVOPS.md](AZURE-DEVOPS.md)).
- **GitHub issue intake** with `autoQueue`, close on merge and a skipped-issue report
  ([GITHUB-INTAKE.md](GITHUB-INTAKE.md)).
- **Verify after deploy**: detect that a merged task is deployed to dev or prod and run the project check.
- **The merge gate** ([GATE.md](GATE.md)): test counts from TRX, JUnit and Jest/Vitest reports, base
  comparison, reruns of flaky tests, secret scan and review rounds.
- **Context documents, the knowledge base and project MCP servers** for agents.
- **Gate and runner hardening:** test counts per project for diff-scoped commands, the secret detector names the line, Node and Nx monorepos, pinned Claude Code output per version (#627, #628, #611, #610).
- **Trust:** the person's decision is worked out from what happened to the change (#604).
- **Safety:** test children run with a fake profile and cannot read secrets (#617).
- **Repository published**: the repository is public, with a README and a contributing guide.

## In progress

- Settings: every stored setting acts or is planned, with a generated reference. #613
- Docs: the roadmap and the Limits sections match the code. #614

## Next

- **Install from a package feed.** #615
- **React to review comments and red CI on the integration pull request.** #612
- **Gate: a test change counts only if the test fails on the base** (#606), **a test that passes only on a rerun needs a person** (#607).
- **Runner: an API-key runner next to the subscription runner.** #609
- **Funnel page: first-pass rate, returns and time to merge.** #605
- **Pool: one model of a task run drives the pool and the UI** (#603), **atomic pool state and lease locks** (#601), **a stopped pool leaves no processes behind** (#600), **a workspace migration for every table** (#602).
- **Pool master: questions that triage leaves to a person stay with a person.** #608
- **Project add reads the repository's own `.autopilot/autopilot.json`.** #634

## Ideas (no issue yet)

Planned or wished for; not committed. Open an issue before starting one.

- Risk classification: a level computed from paths and diff, compared with the declared level, never lowered.
- A rulebook for triage: written rules with ids that every agent-ready or needs-human mark must cite.
- Answering tracker questions in the UI (today they are answered in the tracker).
- A guarded merge mode, next to keeping every merge with a person.
- Story proposals: propose an approach, let a person approve it, then build.
- Exception-watch style scheduled checks that file tasks from a baseline comparison.
- A usage dashboard: plan-limit use per day and cost per run.
- A run-state table with explicit steps and transitions, and stalled-run detection.
- Jira, Linear and GitLab adapters on the same tracker interface.
- Mirror triage and run state to the tracker as comments.
- Adversarial attack pass with an independent judge model.
- Board and event timeline views by tracker column.
- A container or separate OS user as a stronger sandbox for build and test runs.
- Always-on service for the UI.
