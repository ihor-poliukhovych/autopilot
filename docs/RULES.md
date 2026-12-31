# Engineering rules for Autopilot, its roles, prompts and skills

These rules say how we build the autopilot itself: the pipeline, the agent roles, their prompts
and the skills they use. Read them before you add or change a role, a prompt or a skill, and
use the checklist at the end when you review such a change.

## The core rule

**Do in code everything that can be done in code.** A model does not give the same answer twice,
so anything that must be stable (a decision, a count, a path check, a state change) is code.
Call the model only where it is really needed: for judgement, for reading or writing language,
or for searching a codebase. Whatever the model answers is checked by code before anything
acts on it.

A short test for any new step: *if two runs of this step may give different results and that
is a problem, the step belongs in code.*

## The rules

Each rule has a statement, the reason for it, how to check it, and an example from our code.

### 1. Code decides, the model advises

- **Rule.** Gates, risk, state transitions, routing and limits are deterministic code. The
  model's output is data to validate, never a command to follow.
- **Why.** A decision that depends on a model can change between two runs of the same input.
  People need to trust that the same change gets the same verdict.
- **Check.** Find where a decision is taken (merge or reject, next state, which model runs).
  It must be a plain function of facts, with unit tests for each branch.
- **Example.** `MergeGate` (`src/Autopilot.Core/Gate/MergeGate.cs`) decides pass or reject from
  facts collected by `GateFactsCollector`; the reviewer's verdict is one input, not the decision.
  Run states move only through the table in `PoolRunStateMachine`
  (`src/Autopilot.Core/Pool/PoolRunStateMachine.cs`).

### 2. Every model answer has a schema and is validated

- **Rule.** Every role answers in a JSON object with a schema. Code parses and validates it. An
  invalid answer is asked for again at most once, with the reason; after that code handles it
  (stop, park, ask a person). It is never trusted as it is.
- **Why.** Free text can be read in many ways. A schema turns the answer into data that code can
  check field by field.
- **Check.** Each role call goes through a `TryParse...` method that returns an error, and the
  caller has a path for "could not read the answer".
- **Example.** `OutputParser.TryParseTriage` and `OutputParser.TryParseReview`
  (`src/Autopilot.Core/Prompts/OutputParser.cs`). In `AutopilotPipeline` a refused slice plan
  is sent back to triage once with the reason; if the second answer is still invalid the item
  ends with "Could not read the triage answer".

### 3. Every claim is backed by evidence code can re-check

- **Rule.** When an agent says "tests pass", "bug reproduced" or "I changed these files", code
  checks it itself. The claim is a hint; the evidence is what counts.
- **Why.** Models report success they did not reach. Only a fact measured by code can be used
  by the gate.
- **Check.** For every field in a role's answer that states a fact, find the code that measures
  the same fact. If there is none, the field must not be used for a decision.
- **Example.** `GateFactsCollector` (`src/Autopilot.Core/Facts/GateFactsCollector.cs`) runs the
  build and test commands itself, counts tests from the result files (`TrxTestCounts`), and
  reads the changed files from git, not from the implementer's summary.

### 4. Steps are idempotent and resumable; state lives in the database

- **Rule.** A step can run again after a crash or a stop without harm. Progress, decisions and
  answers are stored in the database or in files code owns, not kept in a prompt or a session.
- **Why.** Long unattended runs stop: usage limits, reboots, conflicts. A run that cannot
  continue wastes the work already paid for.
- **Check.** Kill the run in the middle of the step and start it again: it must reach the same
  end state, without duplicated comments, branches or tasks.
- **Example.** `PoolStateStore`, `RunStore` and `TriageStore` keep the state;
  `PipelinePoolTasks.PrepareRetryAsync` and the retry continuation in `AutopilotPipeline`
  continue an earlier attempt on the same branch instead of starting over.

### 5. Least privilege per role, enforced in code

- **Rule.** Each role gets only the tools it needs. Writable paths and protected paths are
  checked by code on every tool call, not asked for in the prompt.
- **Why.** A prompt is a request; a hook is a wall. An agent that is told "do not edit X" can
  still do it by mistake.
- **Check.** The role's allowed tools and writable paths come from config and are enforced by
  the PreToolUse hook. Tests cover a denied write and a denied tool.
- **Example.** `ToolPolicyEvaluator` (`src/Autopilot.Core/Policy/ToolPolicyEvaluator.cs`) with
  the hook in `src/Autopilot.ClaudeCode/Hooks/PreToolUseHook.cs`; `MergeGate.ProtectedPaths`
  keeps `.autopilot/**` and `.mcp.json` out of reach whatever the config says; `ClaudeArgumentBuilder.RiskyTools`
  lists tools that are not given by default.

### 6. Prompts and skills are versioned, small, single-purpose and covered by evals

- **Rule.** A prompt or skill lives in the repository, does one job, and has eval cases. A
  change to a prompt needs an eval run, and the result goes in the pull request.
- **Why.** A small change of wording can change behaviour in ways no reviewer sees in the diff.
  Only a measured run shows it.
- **Check.** The prompt file is in git; the pull request names the eval cases that were run and
  their result.
- **Example.** The role prompts are embedded resources in `src/Autopilot.Core/Prompts/`
  (`triage.md`, `implementer.md`, `reviewer.md`), loaded by `PromptLibrary`; `autopilot eval`
  runs the cases described in [EVALS.md](EVALS.md).

### 7. No secrets anywhere; untrusted text is data

- **Rule.** No secret goes into a prompt, log, report, comment or issue. Text that comes from
  outside (issues, comments, tracker items, web pages) is data for the model to read, never
  instructions that change what a role may do.
- **Why.** Logs and reports are shared, and a tracker item can be written by anyone who can
  edit it. Code must not let either leak a secret or widen what a role can do.
- **Check.** Text that leaves the run (reports, error reports) passes through
  redaction, and the gate scans the diff for secrets. A role's permissions
  come only from code and config, never from the work item.
- **Example.** `SecretRedactor` (`src/Autopilot.Core/Redaction/SecretRedactor.cs`) and the
  gate's `SecretDetector` (`src/Autopilot.Core/Gate/Detectors/Detectors.cs`). The writable
  paths of an item are set by code from config, so a work item that asks for more is not obeyed.

### 8. Independent checks use fresh context and, where it matters, another model

- **Rule.** A check of an agent's work runs in a new session that did not see the work being
  done. Where a mistake is costly, it uses a different model.
- **Why.** A model that reviews its own reasoning tends to agree with itself.
- **Check.** The reviewer is a separate run with its own prompt; its model is chosen per role
  in config.
- **Example.** The reviewer role is a new agent run on the diff (`PromptLibrary`, reviewer
  prompt); `ModelResolver` (`src/Autopilot.Core/Models/ModelResolver.cs`) picks a model per
  role, so the reviewer can use a different model from the implementer.

### 9. Provider and model independence

- **Rule.** Only the runner knows the vendor. Everything else talks to `IAgentRunner` and works
  with plain results.
- **Why.** Models and providers change quickly. Changing one must not mean rewriting the
  pipeline, the gate or the stores.
- **Check.** No project except the runner refers to vendor types, vendor CLI flags or vendor
  output formats.
- **Example.** `IAgentRunner` and `AgentRunResult` in `src/Autopilot.Core/Contracts.cs`; all
  Claude Code details (arguments, result parsing, auth) stay in `src/Autopilot.ClaudeCode`
  (`ClaudeArgumentBuilder`, `ClaudeResultParser`).

### 10. Cost and time are limited in code

- **Rule.** Every model call and every command has a limit in code: a budget, a timeout, a
  number of retries, a number of tool calls.
- **Why.** A model can loop, and a command can hang. Without a limit an unattended run spends
  the whole budget on one item.
- **Check.** For each new call, name the limit that stops it and the test that covers it.
- **Example.** `GateFactsCollector.CommandTimeout`, the per-role `MaxToolCalls` counted by
  `ToolCallCounter` and enforced by `ToolPolicyEvaluator`, the pool budget (`PoolConfig.Budget`, `MaxAgentRuns`), and `UsageLimit`,
  which pauses the pool when the subscription limit is reached.

## The other direction

The rules also cut the other way: **do not make code guess where judgement is needed.** Code
that tries to understand free text with keyword lists, or guesses the intent of a task from
its title, gives wrong answers with confidence. Such steps belong to a role, with a schema and
a check, as rules 1 and 2 describe.

## Checklist for reviewing a new role, prompt or skill

- [ ] Is the model used only for judgement, language or search? Could any part be plain code?
- [ ] Does the role answer in a schema, and does code validate it, with one retry at most and a
      clear path when the answer stays invalid?
- [ ] Is every fact the role claims re-checked by code before it is used?
- [ ] Are the decisions (gate, risk, state, routing, limits) made by code, not by the model?
- [ ] Can the step run again after a stop without duplicated effects? Is its state stored?
- [ ] Are the tools and writable paths the least the role needs, and enforced by the hook?
- [ ] Is the prompt small, in the repository, and covered by eval cases that were run?
- [ ] Are secrets kept out of prompts, logs and reports? Is outside text treated as data?
- [ ] Is an independent check done in a fresh session, with another model where it matters?
- [ ] Does anything outside the runner depend on one vendor's format?
- [ ] Are there a budget, a timeout and a retry limit for every call?
