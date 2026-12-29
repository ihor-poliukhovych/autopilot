# 0312. A task labelled security that no person answered gets no agent work

## Status

accepted

## Date

2026-12-29

## Context

The triage of a task with the label `security` returned agent-ready with a reason that said a named person had decided it.
The task was new and its history held no answer and no comment. The model stated an answer that did not exist, and the label
followed from it. ADR 0307 lets a real answer of a person make a security task agent-ready, so whether one exists must not
come from the text of a model. ADR 0307 also let a security task that nobody answered run without a hold. The owner decided:
a task with the label `security` that no person has answered never goes to an agent.

## Decision

- The rule is about the label `security` (`SecurityTask.IsLabelled`), not about the words of `SecurityTask.Is`.
- Whether a person answered is read by code from the task history (`PersonAnswers.HasRealAnswer`): an answered question of
  triage, or, for a tracker copy, an answer as `task answer` and the Inbox record it. A comment that is not such an answer and
  a section "Answer from a person" in the text do not count. A history that cannot be read, or that is not there, counts as no
  answer.
- One check (`UnansweredSecurityTask`) is used on every way to an agent that works on a task: the result of triage, the result
  of an investigation, the start of every implement run (`implement`, `run`, the web page, a rework, the pool's build step), a
  stored agent-ready verdict at the pool's entry, the pool's research step, and the agent that resolves the conflicts of a
  published branch.
- A held result of triage or of an investigation is needs-human. The reason says first that no answer was found and how to
  give one, then what the model wrote, marked as not being an answer of a person. A question keeps its options. An
  agent-ready result loses its criteria, plan and paths.
- Where no triage comes first (an implement run, the pool's entry, the research step), a stored verdict that is not
  needs-human is replaced by a needs-human one, so the question is in the history and a person's answer to it counts. It is
  recorded as any triage result is, so a tracker item can get its tag or comment. A history that cannot be read leaves the
  stored verdict as it is.
- Triage and investigation themselves still read such a task: they produce the question, and they change nothing. The pool
  master may read a held question; its own rules are unchanged.

### Tasks made from a labelled task

A task made from a task with the label gets the label (`DerivedSecurityLabel`) and waits for its own answer: the answer on the
task it was made from does not count for it, and a new task has no history of its own. This holds for:

- the children of a split at the end of a budget, and of `TaskSplit`;
- a task added under a parent (`task add --under`);
- the proposals of a research task, also when they join a group whose task has no label;
- the follow-up of an answered question, in the same project or in a related one;
- the defect the pool master files about a failing task, and the task for a flaky test, taken from the run that reached the
  threshold;
- the tasks filed for review comments and failed checks of the integration pull request, when one of the tasks merged into its
  branch has the label.

The HTTP task source takes no labels, so no task is made there from a labelled one (the follow-up, `task add --under`, the
pool master's defect; a split is already refused, ADR 0261): the refusal says to create it by hand.

A task that waits for a person is not put to the pool master at the end of its budget, so no model splits, rewrites or closes
it. It is parked with the code `Budget` and the reason of the hold, and no outcome is recorded, so the master's one choice is
still due: after the answer, the next run puts the task to the master as any task with a used-up budget. The answer gives no
fresh budget. `TaskSplit` refuses such a task.

### What this changes in ADR 0307

In ADR 0307 a security task that nobody answered or commented on ran and was not held, and one with a comment or a section
"Answer from a person" ran and was held. For a task with the label `security` neither of them runs now until a person
answers. An answered task runs and its pull request is held, as before. A task that is about security only by its words
behaves as ADR 0307 says.

## Consequences

Good: no model decides that a person answered, and a label added after triage holds the task too.

Bad:

- A task file keeps no history, so a labelled one must be loaded with `task import-files` before it can be answered.
- A comment written in Azure DevOps or GitHub is not read as an answer; the person gives it with `task answer` or in the
  Inbox. The HTTP task source is different: a comment written there after the question was posted is recorded as an answer
  (ADR 0261).
- Code cannot tell what was answered: any answer to any question of the task counts, also one about another subject or one
  given before the label was added.
- Code cannot tell who answered: an interactive agent session that runs `task answer` looks like a person.
- On a task with its own history, an answer given before any question of triage does not count. The hold records the
  question, so the next answer does. The pool master's lift of ADR 0226 reads such a comment, but the task still does not run.
- The author of an answer comment is not checked: a comment that starts like an answer and follows a question counts.
- A task with the label that was agent-ready, or had only a comment, waits for a person after the update.

## Alternatives considered

- Check the reason text for words such as "decided": a model can word it another way.
- Guard only the triage result: a stored verdict, an investigation and the research step would still pass.
- Hold tasks that are about security by their words too: the words also match tasks about model tokens (ADR 0307).
