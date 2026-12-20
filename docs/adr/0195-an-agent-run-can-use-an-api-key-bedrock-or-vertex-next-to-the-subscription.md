# 0195. An agent run can use an API key, Bedrock or Vertex next to the subscription

## Status

accepted

## Date

2026-12-16

## Context

ADR 0003 ran every agent through `claude -p` on a Claude subscription and supported no API key. In daily use 45% of
failed agent calls were the 5-hour usage limit; `claude -p` reports no usage reading, so `stopAtUsagePercent` cannot
act; and the terms for automated use of a subscription have changed before. Teams often need an API or cloud-provider
route anyway (issue 609). `ClaudeEnvironment` removed ANTHROPIC_API_KEY and ANTHROPIC_AUTH_TOKEN from every child so a
stray key could never switch a run to API billing.

## Decision

- A setting `runner` per project and per role (`roles.<role>.runner`, which wins): `subscription` (default), `api`,
  `bedrock` or `vertex`. `apiKeyVariable` names the environment variable that holds the key (default
  ANTHROPIC_API_KEY). Only the name is stored; a value that is not a variable name is refused when the config is read.
- With `api`, Autopilot reads the key from its own environment and sets it on the `claude` process of that run only.
  Bedrock and Vertex set the provider switch and copy the usual provider variables (AWS_*, GOOGLE_*, CLOUD_ML_REGION,
  ANTHROPIC_VERTEX_PROJECT_ID) to that process only.
- Default settings change nothing: `ClaudeEnvironment` still removes ANTHROPIC_* from every run. Gate, build and test
  commands never go through the runner step, so they never get ANTHROPIC_* variables, whatever the runner.
- On an api, bedrock or vertex run, an agent's own shell commands inherit the claude environment (a key or cloud
  credentials), so the hook denies Bash commands that read it: `env`, `printenv`, `set`, `export`, a reference to ANTHROPIC_*, the PowerShell `env:` drive and
  `/proc/*/environ`. The policy flag `DenyEnvironmentReads` is set from the run's runner and is off by default, so the
  rule does not run on subscription runs, whose shell commands are as before.
- The same hook, tool policy and gate apply to both runners. Cost is the cost the run reports (`total_cost_usd`) and is
  stored and shown as for any run.
- When the key variable is missing, doctor reports a failure for the runner and a run on it does not start.
- A person reviews the `ClaudeEnvironment` and `ClaudeAuth` changes before the merge.

## Consequences

A key sits in the environment of a process that runs agent-written commands (the allowed build and test commands). The
hook's environment rule and the allow-listed commands are the guard; a build or test program the agent wrote could still
read its own environment. This is why the key is passed to an api run only and never to the gate. The money cap and the
fallback to the API when the subscription limit is hit are not built (follow-up); the pool budget is not yet in money.

## Alternatives considered

Keeping the subscription only (ADR 0003): leaves the usage-limit failures and the terms risk. Storing the key in the
settings or the workspace database: refused, a key must never be stored. One global switch instead of a setting per role:
less flexible, a cheap triage on the API next to an implementer on the subscription is a normal case.
