# Audit: which inputs the roles read, and from where

Task 685 (ROADMAP P1: read rules, prompts and policy from the base branch, never from the PR branch).
This is a read-only audit. No code was changed. The gaps are listed at the end as follow-up tasks.

Roles covered: gate (`MergeGate`, `GateFactsCollector`), triage, implementer (with the red-test step) and
reviewer. Line numbers are those of this branch at the time of the audit.

## Target design

Every input that decides how a change is judged (project rules, knowledge base entries, rules documents,
protected and risk paths, tool policy, gate config) comes from the **base branch's commit**, read through git
(`git show origin/<base>:<path>`), never from the PR branch or the task worktree. This is the design of
`REVIEW.md` and `approvals.yml` in Claude Ship: a pull request cannot change the rules it is judged by.
When a file is missing on the base commit, the loader falls back to the built-in default (or an empty
value), and does not read the PR branch's copy. A rule file that a PR adds is first used after it is merged.

## Where an input can come from

| Source | Meaning |
|---|---|
| **base commit** | A git object at the commit `ResolveBaseAsync` returns (`AutopilotPipeline.cs:1423`). In a pool run the base branch is swapped for the integration branch (`ProjectServices.cs:50`), so this is the integration branch head. Not changeable by the PR being judged. |
| **integration branch** | Same commits, but the rule file can have been changed by an earlier merged task. |
| **task worktree / PR branch** | The checkout the agent writes in (`ClaudeCodeRunner.cs:39` sets it as the working directory) or the head commit the gate builds. The PR controls it. |
| **main checkout** | The project's own working tree (`_projectRoot`, `AutopilotPipeline.cs:102`). Not the PR, but also not pinned to a commit. |
| **workspace / data folder** | `.autopilot/` of the project, or the workspace project folder when `dataFolder` is set. The workspace database holds the pool settings. |

## Inputs

### 1. Project rules and knowledge base entries (`KbPromptSection`, `ProjectContext`)

| Input | Loaded by | Read from | Gap? |
|---|---|---|---|
| `context` files, e.g. `docs/RULES.md` (triage, implementer, reviewer prompts) | `ProjectContext.LoadAsync` `ProjectContext.cs:41`, listing `:59`, text `:75`; called from `AutopilotPipeline.LoadContextAsync` `AutopilotPipeline.cs:1450` / `:1460` | base commit | No. Also protected from writes: `ContextPaths.ProtectedPatterns` `ContextPaths.cs:61`, used in `BlockedPaths` `AutopilotPipeline.cs:735` and `MergeGate.cs:67`. |
| Knowledge base entries (`docs/knowledge/**`, `docs/adr/**`) | `KbPromptSection.LoadAsync` `KbPromptSection.cs:139` (list `:145`, text `:152`), called `AutopilotPipeline.cs:1470` | base commit, so the integration branch in a pool run | **Observation O1**, see below. The PR is judged by the commit before it, but nothing protects these paths from agent writes. |
| Repository agent assets (`CLAUDE.md`, `AGENTS.md`, skills, when `repoAssets` is on) | `RepoAssetKnowledge.Build` `RepoAssetKnowledge.cs:14`, file read `:75-77`, called from `KbPromptSection.cs:158` with `_projectRoot` (`AutopilotPipeline.cs:1470`) | **main checkout** working tree, not a commit | **Gap G1** (not pinned to the base commit). Off by default (`RepoAssets.None`). |
| `kb_search`, `kb_read`, `kb_list` tools | `KbToolConnector.Read` `KbToolConnector.cs:107`, `KnowledgeScanner.Scan(root, kbPath)` `:93`, `:150`, `:184`; `ForProject` `:29` | main checkout working tree | **Gap G1.** I found no production caller of `ForProject`, only the definition and tests, so this is latent until the tools are wired to a run. Not verified at run time. |
| Knowledge index (`KbIndex`) | `KbIndex.cs:74` scans `root` | main checkout working tree | Same as G1, search only. |

### 2. Prompt overrides (`PromptLibrary`)

| Input | Loaded by | Read from | Gap? |
|---|---|---|---|
| System prompts and output schemas of every role | `PromptLibrary.SystemPrompt` `PromptLibrary.cs:14`, `OutputSchema` `:16`, `ReadResource` `:608` | embedded resources of the Autopilot assembly | No. There is no override mechanism: the text is compiled in, and no project file or setting replaces it. |
| User prompts (rules text, fix-step rules, path rules) | `PromptLibrary.TriagePrompt` `:18`, `ImplementerPrompt` `:192`, `ReviewerPrompt` `:484`, `AppendFixStepRules` `:471` | code, plus the config and context passed in | No. The values passed in are covered by the other tables. |
| `--append-system-prompt-file` | `ClaudeArgumentBuilder.cs:58`, file in the run folder | run folder (harness-written) | No. |

### 3. Protected paths, risk paths and the tool policy (`ToolPolicyEvaluator`, `MergeGate`)

| Input | Loaded by | Read from | Gap? |
|---|---|---|---|
| Built-in protected paths `.autopilot/**` | `MergeGate.ProtectedPaths` `MergeGate.cs:9` | code | No. |
| Risk paths (`riskPaths`) | `MergeGate.Evaluate` `MergeGate.cs:75`; triage `AutopilotPipeline.cs:688`; policy `AutopilotPipeline.cs:1298` | `autopilot.json` (workspace / data folder) | No. |
| Writable paths (`writablePaths`) | `MergeGate.cs:60`; prompts `AutopilotPipeline.cs:553` and others; policy `ClaudeRunFiles.cs:68-73` | `autopilot.json` | No. |
| Test paths (`gate.testPaths`) | `MergeGate.cs:23` (`IsTest`) | `autopilot.json` | No. |
| Tool policy for a run (allowed tools, commands, call limit) | `ClaudeRunFileWriter.BuildPolicy` `ClaudeRunFiles.cs:63-81`; evaluated by `ToolPolicyEvaluator.Evaluate` `ToolPolicyEvaluator.cs:93` (protected `:282`, writable `:287`) | `autopilot.json` role config, written to `policy.json` in the run folder | No. The policy is built before the agent starts and the agent cannot write `.autopilot/**` or the run folder. |
| Configured build and test command lines allowed in Bash | `ToolPolicyEvaluator.EvaluateBash` `ToolPolicyEvaluator.cs:346`, `:374` | `autopilot.json` | No. |
| Test files compared with their base version | `AutopilotPipeline.Steps.cs:403-412` reads from the base commit | base commit | No. `RedTestGuard.cs:42`, `:137`, `:183` read the worktree file only to compare it with the stored base text. |

### 4. `autopilot.json` and `.autopilot/**`

| Input | Loaded by | Read from | Gap? |
|---|---|---|---|
| The whole config | `ConfigLoader.Load` `ConfigLoader.cs:28`, `LoadFile` `:30`, `File.ReadAllText` `:37`; used by `ProjectServices.CreatePipelineAsync` `ProjectServices.cs:33` | `ConfigPath` `ConfigLoader.cs:22`: the workspace project folder, or `<project>/.autopilot/` of the main checkout | No. Never the task worktree. A PR cannot write it: `.autopilot/**` is protected (`MergeGate.cs:9`, `:67`) and `writablePaths` entries that point into it are a config problem (`ConfigLoader.cs:142`). |
| Build, test and setup commands | `GateFactsCollector.cs:300-320`, `:360` | `autopilot.json` | The *command lines* are not a gap. What they run is, see G3b. |
| Pool settings, Autopilot mode, `stayHuman` | `autopilot.json` (`pool.*`), workspace database (`pool.autopilotMode`) | workspace | No. Not read by the gate, triage, implementer or reviewer; only by the pool master. Lines not checked. |
| Evals (`.autopilot/evals/**`) | `EvalCase.EvalsFolder` `EvalCase.cs:55`; hidden from the agent `EvalSnapshot.cs:21` | data folder | No. |
| Diagnostics MCP server | `McpCommand.cs:23-28` | main project, "not a worktree" (`McpCommand.cs:55`) | No. |

### 5. Rules documents and REVIEW-style files

| Input | Loaded by | Read from | Gap? |
|---|---|---|---|
| `docs/RULES.md` or any file in `context` | see row 1 of table 1 | base commit | No. |
| `CLAUDE.md`, `AGENTS.md` in the agent's working directory | Claude Code itself, from the worktree (`ClaudeCodeRunner.cs:39`). `--setting-sources ""` (`ClaudeArgumentBuilder.cs:99`) switches off settings and hooks; the code comment says nothing about memory files | task worktree / PR branch | **Gap G2, unverified.** I did not run Claude Code to check whether it still loads `CLAUDE.md` with that flag. |
| Gate scope `affected`: which test projects run | `GateFactsCollector.PlanFor` `GateFactsCollector.cs:472-476` calls `ProjectGraph.Load(root)` on the **head** checkout (`:53-54`) | task worktree / PR branch | **Gap G3a.** |
| What the build and the tests do | `ShellRunner.RunAsync` of the configured command in the head checkout: `GateFactsCollector.cs:320`, `:360`; test report counts read from the checkout `:359`, `:576` | task worktree / PR branch | **Gap G3b.** Partly inherent: the gate has to build the branch. |

## Gaps

- **G1. Repository agent assets and kb tools come from the main checkout, not a commit.** A hand edit or a checked-out PR branch in the main folder changes the `CLAUDE.md`-style rules and the knowledge tools that the next run is judged by. Off by default.
- **G2. `CLAUDE.md` and `AGENTS.md` in the worktree may be loaded by Claude Code (unverified).** If so, an implementer that edits them (they are writable here) changes the rules its own reviewer run starts with.
- **G3a. The `affected` gate scope reads the project graph from the PR head.** A PR can remove a project reference so that the test projects that cover its change are not selected, and the base run then covers the same reduced set.
- **G3b. Build, setup and test scripts come from the PR branch.** A PR can change a build file or a package script, so that "build and tests pass" means something different from what the base run meant. The count-drop and skip checks (`MergeGate.cs:106`, `:112`) catch only part of this.

Observation **O1** is not a PR-branch gap: knowledge base entries are read from the base commit but are writable by agents (`docs/**` is a writable path), so a merged task can change the rules that later tasks and their reviewers get. A person reviews the final merge, the pool does not.

## Follow-up tasks

### F1. Read repository agent assets and kb tools from the base commit (gap G1)

Description: `RepoAssetKnowledge` and `KbToolConnector` read the main checkout's working tree. Read them from the run's base commit through git, as `KbPromptSection.LoadAsync` already does for the knowledge folder.

Files to change: `src/Autopilot.Core/Knowledge/RepoAssetKnowledge.cs`, `src/Autopilot.Core/Prompts/KbPromptSection.cs`, `src/Autopilot.Core/Tools/KbToolConnector.cs`, `src/Autopilot.Core/Knowledge/KbIndex.cs`, tests under `tests/`.

Acceptance criteria:
- `RepoAssetKnowledge.Build` takes a `GitClient` and a commit, and reads no file from the working tree.
- A test: a rules file that differs between the working tree and the base commit gives the base commit's text in the prompt.
- A test: a file edited only in the working tree does not appear in `KbPromptSection.LoadAsync`.
- `kb_read` and `kb_search` return the base commit's text, or the task is closed with a note that the tools are not wired to runs (decide after checking the wiring).
- `dotnet build "Autopilot.slnx"` and `dotnet test "Autopilot.slnx"` pass.

### F2. Check whether the agent's own `CLAUDE.md` / `AGENTS.md` reach the run, and close it (gap G2)

Description: Run Claude Code with the flags of `ClaudeArgumentBuilder` in a folder that has a `CLAUDE.md`, and record whether it is loaded. If it is, remove the file from the worktree for the run, or make the base commit's version the one on disk, or block writes to it for the implementer.

Files to change: `src/Autopilot.ClaudeCode/ClaudeArgumentBuilder.cs`, `src/Autopilot.Core/Git/GitClient.cs` (worktree creation) or `src/Autopilot.Core/Pipeline/AutopilotPipeline.cs`, a note in `docs/`, tests under `tests/`.

Acceptance criteria:
- A note in `docs/audits/` says which Claude Code version was tested and what was observed (loaded or not).
- If loaded: a test shows that a `CLAUDE.md` or `AGENTS.md` changed in the PR branch is not what the reviewer run sees (the file is the base commit's version, or absent).
- If not loaded: a test pins the argument list so a change to it fails the test.
- Build and test pass.

### F3. Choose the `affected` test projects from the base commit's project graph (gap G3a)

Description: `GateFactsCollector.PlanFor` loads the project graph from the head checkout. Load it from the base checkout, and treat a changed project file as a reason to run the full scope.

Files to change: `src/Autopilot.Core/Facts/GateFactsCollector.cs`, the file that holds `GateScopeSelector` under `src/Autopilot.Core/`, tests under `tests/`.

Acceptance criteria:
- With `gate.scope = affected`, a change that removes a project reference does not shrink the set of test projects: a test shows the full set (or the base graph's set) runs.
- A change to a `*.csproj`, `Directory.Build.props` or `package.json` makes the plan `Full`, and the gate log says why.
- Existing scope tests still pass.
- Build and test pass.

### F4. Flag a change to build and test definition files for a person (gap G3b)

Description: A PR can change what the build and tests do. Make the gate report a change to the build definition files (project files, build props, package scripts, test runner config) as a high-risk finding, whatever `riskPaths` says, and show the list in the gate log.

Files to change: `src/Autopilot.Core/Gate/MergeGate.cs`, `src/Autopilot.Core/Config/` (the default list), tests under `tests/`.

Acceptance criteria:
- A change to one of the listed files adds a `paths.build-definition` finding with `HighRisk: true`.
- The list is a documented constant and can be switched off in `autopilot.json` only by a person editing the file in the workspace (not by a PR).
- A test shows a change to a source file and a test file raises no such finding.
- Build and test pass.

### F5. Decide how knowledge base entries are protected on the integration branch (observation O1)

Description: Needs a decision from the owner first: either protect `docs/knowledge/**` and `docs/adr/**` from agent writes (changes go through `kb_propose`), or accept that a merged task can change them. File this as a question task; do the code only after the answer.

Files to change (if protected): `src/Autopilot.Core/Gate/MergeGate.cs`, `src/Autopilot.Core/Pipeline/AutopilotPipeline.cs` (`BlockedPaths`), `docs/knowledge/`, tests under `tests/`.

Acceptance criteria:
- The decision is written in `DECISIONS.md`.
- If protected: a test shows a change under `docs/knowledge/` gives a `paths.protected` finding and the implementer prompt lists the paths as blocked.
- Build and test pass.
