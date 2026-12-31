# 0335. The code that enforces the safety rules needs a person

## Status

accepted

## Date

2026-12-30

## Context

`MergeGate.NeedsPersonPaths` (ADR 0252) held the prompts, the agent instructions and the workflow files for a person, but not
the code that enforces the rules: the tool policy, the gate itself, the facts it judges, the auto-merge rules, the environment
of child processes, the hook and what the pool master may answer. In a project that does not list them in its own
`riskPaths`, a change that weakens one of them, rated low risk, could be merged without a person.

## Decision

This amends ADR 0252. The built-in list also has:

- `src/Autopilot.Core/Policy/**`: the rules of the hook;
- `src/Autopilot.Core/Gate/**`: the gate, this list included;
- `src/Autopilot.Core/Facts/**`: the facts the gate judges;
- `src/Autopilot.Core/Paths/GlobMatcher.cs`: how every path rule is matched;
- `src/Autopilot.Core/Process/**`: the environment and the containment of child processes;
- `src/Autopilot.Core/PullRequests/AutoMerge.cs` and `GitHubPublisher.cs`: the auto-merge rules and the call that turns it on;
- `src/Autopilot.Core/Pipeline/NeedsPersonHold.cs`: the hold that this list relies on (ADR 0258);
- `src/Autopilot.Core/Pool/PoolMaster*.cs`, `MasterAnswering.cs` and `DeferRules.cs`: what the pool master may answer;
- `src/Autopilot.Core/Pool/PoolAutoMergeGuard.cs`, `PublishedMergeGate.cs` and `SecurityTask.cs`: auto-merge bound to the judged
  commit (ADR 0289), the gate of a published branch (ADR 0301) and what counts as a security task (ADR 0307);
- `src/Autopilot.ClaudeCode/**`: the hook's checks and the arguments Claude Code is started with;
- `src/Autopilot.Cli/Program.cs`, `CliApp.cs` and `Commands/HookCommand.cs`: the entry of the hook, which denies a call when
  anything fails.

The effect is the one of ADR 0258: the change is published as a draft that waits for a person and is never auto-merged. It is
not rejected, no retry is used, and agents may still change these files where the project's own risk paths allow it.

## Consequences

Good: a change to one of these files does not reach the base branch without a person, whatever the project's settings and the
reviewer's rating say.

Bad: small fixes in these folders wait for a person too. The list names this repository's layout and matches nothing in other
projects. It is not complete: `AutopilotPipeline*.cs` calls the hold and the gate, `src/Autopilot.Cli/ProjectServices.cs` hands
the risk paths and leak patterns to the auto-merge rules, `Config/ContextPaths.cs` builds the protected paths, and other code
can still lead around a rule. That is found by review.

## Alternatives considered

- Only the project's `riskPaths`: a project's settings can leave a folder out, and a risk path makes the gate reject the
  change, while a built-in path holds it as a draft.
- `src/Autopilot.Core/Pipeline/**` and `Pool/**` in full: most changes of this repository touch them, so almost every change
  would wait for a person.
- Only the files of `src/Autopilot.ClaudeCode` that build the hook and the arguments: the folder is small, and its other
  files choose the executable, the sign-in and the environment.
