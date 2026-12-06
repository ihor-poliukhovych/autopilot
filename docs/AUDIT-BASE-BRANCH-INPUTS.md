# Audit: gate and review inputs that can come from the PR branch

Task 685 (ROADMAP P1: project rules, prompts and protected-path config come from the base branch's commit, so a pull
request cannot change the rules it is judged by; the design of `REVIEW.md` and `approvals.yml` in Claude Ship).
This is a read-only audit: no code, test or project file was changed. Line numbers are those of this branch when
the audit was written. Nothing was run; every statement comes from reading the code.

"Base commit" is the commit `AutopilotPipeline.ResolveBaseAsync` returns (`AutopilotPipeline.cs:1963`). In a pool run
the caller swaps the base branch for the integration branch before anything reads it (`ProjectServices.cs:49-50`).

## Summary

| # | Input | Read from | PR can change it? |
|---|---|---|---|
| 1 | `autopilot.json` and gate settings | repo running autopilot (workspace folder or main checkout) | No |
| 2 | Build, setup and test commands as text | same as 1 | No |
| 3 | What those commands run (build files, scripts, test config) | PR branch checkout | **Yes** |
| 4 | Affected-test selection (`gate.scope = affected`) | PR branch checkout | **Yes** |
| 5 | Prompt files and prompt overrides | embedded in the autopilot assembly | No |
| 6 | Project rules documents (`context`) | base commit | No |
| 7 | Knowledge base entries (`docs/knowledge`, `docs/adr`) | base commit | No, but see 7 |
| 8 | Repository agent assets (`CLAUDE.md`, `AGENTS.md`, skills) read for the prompt | main checkout working tree | Not the PR; not pinned |
| 9 | `CLAUDE.md` and `AGENTS.md` that Claude Code itself may load | PR branch worktree | **Possibly** (unverified) |
| 10 | `kb_*` tools | main checkout working tree | Not the PR; not pinned |
| 11 | `MergeGate.ProtectedPaths` | code | No |
| 12 | Protected-path config (risk, writable, test paths, context protection) | repo running autopilot | No |
| 13 | Config under `.autopilot/**` | repo running autopilot | No |

## 1. The config: `autopilot.json` and the gate settings

- **Code:** `src/Autopilot.Core/Config/ConfigLoader.cs:22` (`ConfigPath`), `:28` (`Load`), `:37` (`File.ReadAllText`);
  called from `src/Autopilot.Cli/ProjectServices.cs:33`. Gate settings (`gate.testPaths`, size limits, scope,
  `requireTestChange`) are fields of the same file, used in `src/Autopilot.Core/Gate/MergeGate.cs:18` and `:23`.
- **Read from:** the repo running autopilot: the workspace project folder when `dataFolder` is set, else
  `<project>/.autopilot/` of the main checkout. Never the task worktree and never a git ref.
- **Risk:** none from a PR while the config sits outside the worktree and `.autopilot/**` is protected. The one
  weak point is a project with `.autopilot/` in the repo: the file is whatever the main checkout has on disk, so a
  person who checks out a PR branch in the main folder changes the rules of every run that starts then.
- **Fix:** read the config of a repo-local project with `git show <base-sha>:.autopilot/autopilot.json`; when the file is
  missing on the base commit, use the main checkout's file (today's behaviour) and log a warning.

## 2. Build, setup and test command lines

- **Code:** `src/Autopilot.Core/Facts/GateFactsCollector.cs:385` (setup), `:403` (build), `:443` (test),
  `:612-615` (affected test command). The text comes from `config.Commands.*`.
- **Read from:** the config (row 1), so the repo running autopilot. The agent's allowed Bash command lines also come
  from the config (`ClaudeRunFiles.cs:74`, `ToolPolicyEvaluator.cs:415`).
- **Risk:** a PR cannot change the command line. What the line does is row 3.
- **Fix:** none beyond row 1.

## 3. What the build and test commands run

- **Code:** `GateFactsCollector.cs:403` and `:443` run the configured command with the PR head checkout as the working
  folder; test result files are counted from that checkout (`:442`, `:651`, `:658`).
- **Read from:** the PR branch checkout. The gate has to build the branch, so this is partly unavoidable.
- **Risk:** a PR can edit a project file, a build script, `package.json` scripts or the test runner config, so that
  "build and tests pass" means less than it did on the base (tests excluded, a project dropped, a step turned into a
  no-op). The gate's count-drop and skip checks catch only part of this.
- **Fix:** report a change to a documented list of build-definition files as a high-risk finding even when they are in
  `writablePaths`, and compute that list against the base commit (`git diff <base-sha> <head>`); when the list is not
  configured, use a built-in default.

## 4. Affected-test selection

- **Code:** `GateFactsCollector.cs:53-58` runs the branch first and plans from it; `:565` calls
  `ProjectGraph.Load(root)` on the head checkout.
- **Read from:** the PR branch checkout.
- **Risk:** a PR that removes a project reference or edits a project file can shrink the set of test projects, and
  the base run then covers the same reduced set (`:55-56`), so the count comparison sees no drop.
- **Fix:** load the project graph from a checkout of the base commit and use the full scope when any project file
  changed; when the base graph cannot be loaded, run the full scope.

## 5. Prompt files and prompt overrides

- **Code:** `src/Autopilot.Core/Prompts/PromptLibrary.cs:14` (`SystemPrompt`), `:16` (`OutputSchema`), `:688`, `:690`
  (second opinion), `:796-799` (`ReadResource`, `GetManifestResourceStream`).
- **Read from:** resources compiled into the autopilot assembly, so the repo running autopilot. No file in the project
  and no setting overrides a prompt; I found no override mechanism.
- **Risk:** none from a PR today. If an override is added, it must not be read from the worktree.
- **Fix:** when a per-project prompt override is built, read it with `git show <base-sha>:<path>` and fall back to the
  embedded prompt when the file is missing on the base branch.

## 6. Project rules documents (`context` files)

- **Code:** `src/Autopilot.Core/Prompts/ProjectContext.cs:41` (`LoadAsync`), `:59` (`ListFilesAtAsync`), `:75`
  (`ReadFileAtAsync`); called from `AutopilotPipeline.cs:2001` inside `LoadContextAsync` (`:1991`). There is no
  `REVIEW.md` loader; a REVIEW-style file is just another `context` entry.
- **Read from:** the base commit. This is already the target design.
- **Risk:** none from the PR being judged. The PR's own change to a rules file only counts after it is merged. The
  files are write-protected for agents: `ContextPaths.ProtectedPatterns` (`src/Autopilot.Core/Config/ContextPaths.cs:61`),
  used in `MergeGate.cs:67`, `AutopilotPipeline.cs:1052` and `:1825`.
- **Fix:** none. Fallback today: a missing file is skipped (`ProjectContext.cs:59`), and the doctor warns about it.

## 7. Knowledge base entries

- **Code:** `src/Autopilot.Core/Prompts/KbPromptSection.cs:199` (`LoadAsync`), `:205` (list), `:212` (read); called
  from `AutopilotPipeline.cs:2011`.
- **Read from:** the base commit (the integration branch head in a pool run).
- **Risk:** a PR does not change what it is judged by. But `docs/**` is a writable path, and these paths are not
  protected, so a merged task changes the rules that later tasks and their reviewers get, and the pool merges
  without a person. This is a policy question, not a read-from-the-branch gap.
- **Fix:** decide with the owner: protect `docs/knowledge/**` and `docs/adr/**` from agent writes (changes go through
  `kb_propose`) or accept the risk. Fallback when protected: a missing path is empty, as now.

## 8. Repository agent assets read for the prompt

- **Code:** `KbPromptSection.cs:218` calls `RepoAssetKnowledge.Build(projectRoot, ...)`; `RepoAssetKnowledge.cs:14`
  (`Build`), `:21` (`RepoAssetDetector.Detect(root)`), `:77` (`File.ReadAllText`). `projectRoot` is passed at
  `AutopilotPipeline.cs:2011`.
- **Read from:** the main checkout's working tree, not a commit and not the task worktree. Off unless `repoAssets` is set.
- **Risk:** not the PR, but the text is not pinned to the base commit: a branch checked out or an edit made in the
  main folder changes the rules text the next run uses.
- **Fix:** list and read the assets with `ListFilesAtAsync` and `ReadFileAtAsync` at the base commit, as
  `ProjectContext` does; if the file is missing there, leave the asset out.

## 9. `CLAUDE.md` and `AGENTS.md` loaded by Claude Code itself

- **Code:** the agent starts with the task worktree as working folder (`src/Autopilot.ClaudeCode/ClaudeCodeRunner.cs:48`)
  and `--setting-sources` with an empty value (`ClaudeArgumentBuilder.cs:99`; the comment at `:94-97` says what was
  observed for settings and does not mention memory files).
- **Read from:** the PR branch worktree, if Claude Code loads these files at all. **Unverified**: I did not run it.
- **Risk:** if loaded, an implementer that edits `CLAUDE.md` or `AGENTS.md` (both writable here) changes the rules its own
  reviewer run starts with.
- **Fix:** first test whether the flags stop the load. If not, write the base commit's version of the file into the
  worktree before each reviewer run, or remove it when the base has none.

## 10. The `kb_search`, `kb_read` and `kb_list` tools

- **Code:** `src/Autopilot.Core/Tools/KbToolConnector.cs:29` (`ForProject`), `:93`, `:150`, `:184`
  (`KnowledgeScanner.Scan(root, ...)`), `:185` (`RepoAssetKnowledge.Build(root, ...)`); `KbIndex.cs:74`, `:97`.
- **Read from:** the `root` they are given, which is the main checkout's working tree when wired to a project.
  I did not find the call that wires `ForProject` into a run; check that before filing a task.
- **Risk:** as row 8: not the PR, but not pinned; an agent can be answered from a different text than the prompt got.
- **Fix:** read the entries from the base commit through `GitClient`, with the working tree as fallback only when the
  base commit has no knowledge folder.

## 11. `MergeGate.ProtectedPaths`

- **Code:** `src/Autopilot.Core/Gate/MergeGate.cs:9` (`[".autopilot/**"]`), used at `:67`; also
  `ClaudeRunFiles.cs:73` and `AutopilotPipeline.cs:1052`. The policy checks are `ToolPolicyEvaluator.cs:349` and `:578`.
- **Read from:** code, so the repo running autopilot. A PR cannot change it.
- **Risk:** none from a PR. The list holds one pattern only: the rule files in `docs/` and the gate's own source are
  not on it (see rows 7 and 12).
- **Fix:** none for the read. If the list grows, keep it in code, not in a file of the repo.

## 12. Protected-path config: risk, writable, test paths and context protection

- **Code:** `riskPaths` at `MergeGate.cs:75` and `AutopilotPipeline.cs:623`, `:993`, `:1825`; `writablePaths` at
  `MergeGate.cs:60`, `AutopilotPipeline.cs:833`, `:1088`, `:1332` and `ClaudeRunFiles.cs:72`; `gate.testPaths` at
  `MergeGate.cs:23`; context protection `ContextPaths.cs:61`.
- **Read from:** the config of row 1, so the repo running autopilot.
- **Risk:** none while row 1 holds: a PR cannot change the lists, so it cannot narrow `riskPaths` or widen
  `writablePaths` for itself.
- **Fix:** same as row 1; when a repo-local file is missing on the base commit, use the main checkout's.

## 13. Everything else under `.autopilot/**`

- **Code:** tasks, runs and evals live in the data folder (`ConfigLoader.cs:22`); `EvalCommand.cs:56` refuses
  workspace projects. Hooks and policy files for a run are written by the harness into the run folder
  (`ClaudeRunFiles.cs:174`).
- **Read from:** the repo running autopilot (data folder or main checkout), never the worktree.
- **Risk:** none from a PR: `.autopilot/**` is protected for agents and the gate rejects a change to it (`paths.protected`).
  A repo-local `.autopilot/` that a person edits in a PR is a human change and is reviewed.
- **Fix:** none, except row 1 for repo-local projects.

## Proposed follow-up tasks (in order, none filed)

1. Flag a change to build and test definition files as high risk in the gate (rows 3 and 4).
2. Plan `gate.scope = affected` from the base commit's project graph, and run the full scope when a project file changed (row 4).
3. Check whether Claude Code loads `CLAUDE.md` and `AGENTS.md` with the run flags, then pin the base commit's version for the reviewer (row 9).
4. Read repository agent assets and the `kb_*` tools from the base commit (rows 8 and 10).
5. Read a repo-local `.autopilot/autopilot.json` from the base commit, with the main checkout's file as fallback (row 1).
6. Ask the owner whether `docs/knowledge/**` and `docs/adr/**` should be protected from agent writes (row 7).
7. Before adding any per-project prompt override, require it to be read from the base commit (row 5).
