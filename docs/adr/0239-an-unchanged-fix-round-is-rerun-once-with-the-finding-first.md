# 0239. An unchanged fix round is rerun once with the finding first, and a reason parks the task as a question

## Status

accepted

## Date

2026-12-20

## Context

ADR 0052 decision 2 sends a task to a person when a fix round for the reviewer's findings commits nothing. In one day
(issue 785) this happened to three tasks in three projects. Each finding was concrete and small: a unit test the spec
asked for, a documentation file the task asked for, and a note whose sections were left as "to fill in" because the agent
could not read the web pages. The person's whole job was to repeat the finding as a note and requeue.

## Decision

This replaces ADR 0052 decision 2 for the case of a fix round that commits nothing. The rest of decision 2 stands: a
finding the implementer lists in `notFixed` while the reviewer still asks for changes, and findings only on blocked
paths (ADR 0208), still end the run for a person.

1. **One rerun.** When a fix round for the reviewer's findings commits nothing, the pipeline runs the implementer once
   more on the same branch. The prompt starts with the reviewer's open finding as its first instruction and asks for the
   reason in `notFixed` if it again changes nothing. This holds for the fix round of the review step and for the fix
   round at the gate.
2. **It cannot loop.** The rerun takes one fix round of the cap (`FixRoundCap`) and happens once per open finding. At
   the cap, or when the finding was already rerun, the run ends as ADR 0052 says.
3. **A change goes on as normal.** When the rerun commits, the run continues as after any fix round: a new review, then
   the gate. The reviewer's verdict must still approve, so no merge gate check is loosened.
4. **A reason is a question.** When the rerun again changes nothing and the implementer gives a reason in `notFixed`
   (for example no web access, or a file outside its writable paths), the run is rejected with
   `ImplementResult.QuestionReason`, and the pool parks the task with `ParkCode.CannotFix`, which shows as a question,
   without a master run and without a retry. When it gives no reason, the run ends as `FindingStands` ("a person
   decides").
5. **The report names both.** `REJECTED.md` and the park reason name the open finding and the implementer's own reason.
6. **Switch.** `AutopilotPipelineOptions.RerunUnchangedFix` turns the rerun on; the CLI sets it. Left off, a run ends
   as ADR 0052 says.

## Consequences

Good: a small concrete finding that the first round ignored is closed without a person. A finding the agent cannot
fix arrives as a question with the agent's reason instead of a bare "a person decides".

Bad: an agent that ignores a finding twice costs one more implementer run. The reason is the implementer's own word.

## Alternatives considered

- Leave decision 2 as it is and have the person add the finding as a note. Rejected: that is the work this removes.
- Rerun more than once. Rejected: a second unchanged round is the case ADR 0052 was made for.
