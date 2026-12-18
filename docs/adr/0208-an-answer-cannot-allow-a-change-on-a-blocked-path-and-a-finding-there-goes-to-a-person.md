# 0208. An answer cannot allow a change on a blocked path, and a finding there goes to a person

## Status

accepted

## Date

2026-12-18

## Context

Issue 721: a task needed an additive EF migration under `**/Migrations/**`, a risk path. Triage asked a person; the answer
said "the agent writes the migration". Triage then marked the task agent-ready, but the implementer's tool policy blocks
that path (ADR 0091) and `dotnet ef` is not on the shell allow list. The reviewer flagged the missing migration as
blocking, the fix round could not change anything, and the run was rejected after four rounds.

## Decision

This extends ADR 0091 and ADR 0163. The ProtectedPaths check and the shell allow list stay as they are.

- Triage uses the same blocked paths as the tool policy: the built-in protected paths, the project's risk paths and the
  context files. The triage prompt says only a person can change files there, and that an answer which allows such a
  change does not make the task agent-ready.
- In code, an agent-ready triage result whose `writePaths` or task paths match a blocked path becomes needs-human. The
  reason names the path and says a person must make that change. Code does not read the paths named in a person's
  answer; the triage prompt reads the answers and tells triage to say needs-human when one allows a change there.
- A reviewer finding whose file is on a blocked path and that is not about security is moved to the review notes
  (`OutOfScopeFindings.ApplyBlocked`), as ADR 0163 does for findings outside the writable paths. When such findings are
  all that is open, the run ends as needs a person: the task is parked with the code `FindingStands` and the finding
  text is in the park reason. It is not rejected after N review rounds.
- A security finding stays blocking, as ADR 0163 says.

## Consequences

Good: a task whose answer allows a risk-path change is never agent-ready on paper only, and no review round is spent on
a finding nobody in the run can fix.

Bad: a project that wants the agent to write migrations must list that path as writable and not as a risk path; that is a
decision for a person, not for an answer to a triage question. Limit: an answer that allows a blocked path is caught only when
triage puts that path in `writePaths` or `taskPaths`, or when the prompt's rule makes triage say needs-human.

## Alternatives considered

- Let an answer unlock the path and add `dotnet ef` to the allow list for that task. This loosens a security check on
  protected paths.
- Reject the run and let the reviewer keep the finding. This is what happened in issue 721.
