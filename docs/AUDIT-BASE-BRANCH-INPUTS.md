# Audit: gate and review inputs that can come from the PR branch

Task 685 (ROADMAP P1: project rules, prompts and protected-path config come from the base branch's commit, so a pull
request cannot change the rules it is judged by). This is a read-only audit: no code, test or project file was changed.
Line numbers are those of the base this report was written on (`54e60107`). No agent or gate run was made to confirm a
risk; every statement comes from reading the code.

"Base commit" is the commit `AutopilotPipeline.ResolveBaseAsync` returns
(`src/Autopilot.Core/Pipeline/AutopilotPipeline.cs:2220`). A pool run, or a run of one task of a release, first swaps
the base branch for the integration or release branch (`src/Autopilot.Cli/ProjectServices.cs:49-50`,
`src/Autopilot.Cli/Commands/PipelineCommands.cs:327`).

## Summary

| # | Input | Read from | PR can change it? |
|---|---|---|---|
| 1 | `autopilot.json` and gate settings | repo running autopilot (workspace folder or main checkout) | No |
| 2 | Build, setup and test commands as text | repo running autopilot | No |
| 3 | What those commands run (build files, scripts, test config) | PR branch checkout | **Yes** |
| 4 | Affected-test selection (`gate.scope = affected`) | PR branch checkout | **Yes** |
| 5 | Prompt files and prompt overrides | repo running autopilot (embedded in the assembly) | No |
| 6 | Project rules documents (`context`), REVIEW-style files | base commit | No |
| 7 | Knowledge base entries and ADRs | base commit for the prompt; PR worktree for entries opened later | **Partly** |
| 8 | Repository agent assets (`CLAUDE.md`, `AGENTS.md`, skills) read for the prompt | repo running autopilot (main checkout working tree) | Not the PR; not pinned |
| 9 | `CLAUDE.md` and `AGENTS.md` that Claude Code itself may load | PR branch worktree | **Possibly** (unverified) |
| 10 | Knowledge base MCP tools (`kb_search`, `kb_read`) | repo running autopilot (main checkout working tree) | Not the PR; not pinned |
| 11 | `MergeGate.ProtectedPaths` and `MergeGate.NeedsPersonPaths` | repo running autopilot (code) | No |
| 12 | Protected-path config (risk, writable, test paths, context protection) | repo running autopilot | No |
| 13 | Other config under `.autopilot/**` | repo running autopilot | No |

## 1. The config: `autopilot.json` and the gate settings

- **File:** `autopilot.json`, in the workspace project folder or `<project>/.autopilot/`.
- **Code:** `src/Autopilot.Core/Config/ConfigLoader.cs:22` (`ConfigPath`), `:28` (`Load`), `:37` (`File.ReadAllText`);
  called from `src/Autopilot.Cli/ProjectServices.cs:33`. The gate takes its settings from it at
  `src/Autopilot.Core/Gate/MergeGate.cs:32`.
- **Read from:** the repo running autopilot: the workspace project folder when there is a data folder, else the main
  checkout. Never the task worktree and never a git ref.
- **Risk:** none from a PR while the config sits outside the worktree. For a repo-local `.autopilot/` the file is
  whatever the main checkout has on disk, so checking out a PR branch there changes the rules of every run that starts then.
- **Fix:** read a repo-local config with `git show <base-sha>:.autopilot/autopilot.json`; when it is missing on the base
  commit, use the main checkout's file (today's behaviour) and log a warning.

## 2. Build, setup and test command lines

- **File:** `autopilot.json` (`commands.setup`, `commands.build`, `commands.test`).
- **Code:** loaded at `ConfigLoader.cs:37`; used at `src/Autopilot.Core/Facts/GateFactsCollector.cs:553` (setup), `:571`
  (build), `:613` and `:618` (test), `:820` (affected test command).
- **Read from:** the repo running autopilot. The agent's allowed command lines are passed on at
  `src/Autopilot.ClaudeCode/ClaudeRunFiles.cs:74` and `:77` and checked at
  `src/Autopilot.Core/Policy/ToolPolicyEvaluator.cs:415`.
- **Risk:** a PR cannot change the command line. What the line does is row 3.
- **Fix:** as row 1: read the file at the base commit, and use the main checkout's file when it is missing there.

## 3. What the build and test commands run

- **Files:** project files, build scripts, `package.json` scripts, test runner config, committed in the repository.
- **Code:** `GateFactsCollector.cs:548` checks out the commit under test, and `:571` and `:618` run the commands there.
  When the harness' own TRX folder is not used (`gate.testReport` set, or not `dotnet test`), test counts are read from
  report files in that checkout (`:617`, `:626`, `:880`).
- **Read from:** the PR branch checkout. The gate has to build the branch, so this is partly unavoidable.
- **Risk:** a PR can edit these files so that "build and tests pass" means less than on the base (tests excluded, a step
  turned into a no-op, a report written by a script). The count and skip checks (`MergeGate.cs:151`, `:172`) catch only part.
- **Fix:** report a change to a built-in list of build-definition files as a high-risk finding, as `NeedsPersonPaths`
  does. The list lives in code, so a file missing on the base branch does not matter.

## 4. Affected-test selection

- **Files:** every `*.csproj` of the checkout.
- **Code:** `GateFactsCollector.cs:57-60` runs the branch first and gives its plan to the base run; `:771` calls
  `ProjectGraph.Load(root)` (`src/Autopilot.Core/Gate/GateScopeSelector.cs:35`) on the head checkout.
- **Read from:** the PR branch checkout.
- **Risk:** a PR that removes a project reference or changes what marks a test project can shrink the set of test
  projects, and the base run covers the same reduced set, so the count comparison sees no drop. Also, a change only under
  `docs/` or to `*.md` runs no test (`GateScopeSelector.cs:107`, `:181`), even when a test reads those files.
- **Fix:** build the graph from the base commit's project files as well and run the union of both selections; when a
  project file is missing on the base or the base graph cannot be loaded, run the full scope.

## 5. Prompt files and prompt overrides

- **Files:** `src/Autopilot.Core/Prompts/*.md` and `*.schema.json`, compiled into the assembly.
- **Code:** `src/Autopilot.Core/Prompts/PromptLibrary.cs:14` (`SystemPrompt`), `:16` (`OutputSchema`), `:688`, `:690`
  (second opinion), `:796-799` (`ReadResource`); used at `AutopilotPipeline.cs:2076` and `:2080`.
- **Read from:** the repo running autopilot (the installed build). The `overrides` used at `:2076` come from the calling
  code; I found no project file or setting that replaces a prompt text.
- **Risk:** none for the run that judges a PR. In this repository the prompts are source files, so a merged change reaches
  later runs after the next install; the gate asks a person for the `.md` files (`MergeGate.cs:22`), not the schema files.
- **Fix:** add the schema files to that list. A future per-project override should be read with
  `git show <base-sha>:<path>` and fall back to the embedded prompt when the file is missing on the base branch.

## 6. Project rules documents (`context` files) and REVIEW-style files

- **Files:** the paths in `context` of `autopilot.json`.
- **Code:** `src/Autopilot.Core/Prompts/ProjectContext.cs:41` (`LoadAsync`), `:59` (`ListFilesAtAsync`), `:75`
  (`ReadFileAtAsync`); called at `AutopilotPipeline.cs:2258` in `LoadContextAsync` (`:2248`). I found no separate
  `REVIEW.md` loader; such a file counts only as a `context` entry.
- **Read from:** the base commit. This is already the target design.
- **Risk:** none from the PR being judged. Agents may not write these files (`AutopilotPipeline.cs:2082`,
  `src/Autopilot.Core/Config/ContextPaths.cs:61`), and the gate rejects such a change (`MergeGate.cs:81-86`).
- **Fix:** none. Keep the current fallback, where a path missing on the base commit adds no text.

## 7. Knowledge base entries and ADRs

- **Files:** `docs/knowledge/**`, `docs/adr/**`.
- **Code:** `src/Autopilot.Core/Prompts/KbPromptSection.cs:199` (`LoadAsync`), `:205` (list), `:212` (read); called at
  `AutopilotPipeline.cs:2268`.
- **Read from:** the base commit for the text and the index put into the prompt. The prompt lists further entries by path
  (`KbPromptSection.cs:76`); an agent without the `kb_read` tool can only open such a path in its working folder, which is
  the PR worktree.
- **Risk:** a PR can edit an ADR or a knowledge entry, and a reviewer that opens it reads the new text as the rule. These
  folders are not in the built-in protected or needs-person lists, so a merged change can also steer later tasks.
- **Fix:** write the base commit's copy of the listed entries (`git show <base-sha>:<path>`) into a read-only folder of
  the run and list those paths. An entry missing on the base commit is not listed.

## 8. Repository agent assets read for the prompt

- **Files:** `CLAUDE.md`, `AGENTS.md`, skills and similar assets of the repository.
- **Code:** `KbPromptSection.cs:218` calls `RepoAssetKnowledge.Build(projectRoot, ...)`;
  `src/Autopilot.Core/Knowledge/RepoAssetKnowledge.cs:14` (`Build`), `:21` (`RepoAssetDetector.Detect`), `:77`
  (`File.ReadAllText`).
- **Read from:** the repo running autopilot: the main checkout's working tree, not a commit and not the task worktree.
  Controlled by the `repoAssets` setting.
- **Risk:** not the PR, but not pinned: a branch checked out or an edit in the main folder changes the next run's rules.
- **Fix:** list and read the assets at the base commit, as `ProjectContext` does; an asset missing there is left out.

## 9. `CLAUDE.md` and `AGENTS.md` loaded by Claude Code itself

- **Files:** `CLAUDE.md`, `AGENTS.md` in the task worktree.
- **Code:** the agent starts in the task worktree (`src/Autopilot.ClaudeCode/ClaudeCodeRunner.cs:48`) with
  `--setting-sources` set to an empty value (`src/Autopilot.ClaudeCode/ClaudeArgumentBuilder.cs:99`).
- **Read from:** the PR branch worktree, if Claude Code loads these files at all. **Unverified:** I did not test whether
  the flag stops it.
- **Risk:** if loaded, an implementer that edits them changes the rules its own reviewer run starts with. The gate does
  ask a person for such a change (`MergeGate.cs:17-18`, `:96-101`), but the reviewer has run by then.
- **Fix:** first test whether the load happens. If it does, put the base commit's version in the worktree for the
  reviewer run, and remove the file when the base has none.

## 10. The knowledge base MCP tools

- **Files:** the knowledge folder and repository assets.
- **Code:** `src/Autopilot.Cli/Commands/McpCommand.cs:55` builds the connector on `target.RepoRoot`;
  `src/Autopilot.Core/Tools/KbToolConnector.cs:71`, `:93`, `:150`, `:184-185`;
  `src/Autopilot.Core/Knowledge/KbIndex.cs:74`, `:97`.
- **Read from:** the repo running autopilot (main checkout working tree). The command's description says this server is
  for the Ask box; I did not find it wired into a pipeline role.
- **Risk:** I found no effect on how a PR is judged today. Wired into roles as it is, answers would not be pinned.
- **Fix:** before a role gets these tools, read entries at the base commit through `GitClient`; an entry missing there is
  not found.

## 11. `MergeGate.ProtectedPaths` and `MergeGate.NeedsPersonPaths`

- **File:** `src/Autopilot.Core/Gate/MergeGate.cs`.
- **Code:** `ProtectedPaths` (`.autopilot/**`) at `:9`, used at `:81`, `AutopilotPipeline.cs:1255` and
  `ClaudeRunFiles.cs:73`; the policy checks are `ToolPolicyEvaluator.cs:349` and `:587`. `NeedsPersonPaths` (ADR 0091,
  0252, 0335) is used by `MergeGate.Evaluate` and by `AutoMergeRules` in `AutoMerge.cs`.
- **Read from:** the repo running autopilot (compiled code). A PR cannot change the lists the running gate uses.
- **Risk:** none for the PR being judged. `NeedsPersonPaths` did not list the gate's own source, so for this repository
  a change that weakens later gates needed a person only if `riskPaths` said so. Since ADR 0335 it does.
- **Fix:** keep both lists in code, so no fallback for a missing file is needed. Done: `src/Autopilot.Core/Gate/**` and the
  other code that enforces the rules are in the list (ADR 0335).

## 12. Protected-path config: risk, writable, test paths and context protection

- **File:** `autopilot.json` (`riskPaths`, `writablePaths`, `gate.testPaths`, `context`).
- **Code:** loaded at `ConfigLoader.cs:37`. `writablePaths`: `MergeGate.cs:74`, `AutopilotPipeline.cs:964`.
  `riskPaths`: `MergeGate.cs:89`, `AutopilotPipeline.cs:2082`. `gate.testPaths`: `MergeGate.cs:37`. Context protection:
  `ContextPaths.cs:61`, `MergeGate.cs:81`.
- **Read from:** the repo running autopilot.
- **Risk:** none while row 1 holds: a PR cannot narrow `riskPaths` or widen `writablePaths` for itself.
- **Fix:** as row 1: read the file at the base commit, and use the main checkout's file when it is missing there.

## 13. Other config under `.autopilot/**`

- **Files:** the rest of a repo-local `.autopilot/` (or the workspace data folder), for example evals.
- **Code:** `src/Autopilot.Cli/Commands/EvalCommand.cs:54-56` (evals work only on a repo-local folder). The diagnostics
  MCP server loads the config again (`McpCommand.cs:27-28`) and takes its log source from it. The run's policy file is
  written by the harness into the run folder (`ClaudeRunFiles.cs:174`).
- **Read from:** the repo running autopilot (data folder or main checkout), not the task worktree.
- **Risk:** none from a PR: `.autopilot/**` is blocked for agents and the gate rejects a change to it
  (`MergeGate.cs:81-86`).
- **Fix:** none beyond row 1, with the same fallback to the main checkout's file.

## Proposed follow-up tasks (in order, none filed)

1. Give agents the base commit's copy of listed knowledge entries and ADRs, not the PR worktree's (row 7).
2. Check whether Claude Code loads `CLAUDE.md` and `AGENTS.md` with the run flags, and pin the base version if it does (row 9).
3. Flag a change to build and test definition files as high risk in the gate (row 3).
4. Select affected tests from both the base and the branch project graph (row 4).
5. Read repository agent assets from the base commit, and the kb tools too before any role gets them (rows 8 and 10).
6. Read a repo-local `.autopilot/autopilot.json` from the base commit, with the main checkout's file as fallback (rows 1 and 12).
7. Add the gate source and the prompt schema files to the paths that need a person (rows 5 and 11).
