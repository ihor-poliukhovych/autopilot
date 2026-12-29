# 0312. Triage of a security task without a person's answer is guarded in code

## Status

accepted

## Date

2026-12-29

## Context

The triage of a task with the label `security` returned agent-ready with a reason that said a named person had decided it.
The task was new and its history held no answer and no comment. The model stated an answer that did not exist, and the label
followed from it. ADR 0307 lets a real answer of a person make a security task agent-ready, so that claim must not come from
the text of the model.

## Decision

- In `TriageOneAsync`, after the answer is parsed and before it is saved, a task with the label `security`
  (`SecurityTask.IsLabelled`) whose history has no real answer (`PersonAnswers.HasRealAnswer` over the earlier questions and the
  local answers) is not given any label but needs-human, whatever the model said.
- When the guard changes the label, code writes the stored and recorded reason (`NoPersonAnswerReason`): no answer of a person
  was found in the task history. The model's reason, options, plan, slices and task paths are not stored.
- The guard only makes triage stricter. A needs-human result is left as it is (its question and options are real work for a
  person); the guard never turns it into agent-ready and adds no path to agent-ready.
- A task without the label is not changed, also when its text only mentions security or tokens. The words of
  `SecurityTask.Is` keep their other uses.
- The pool already holds such a task at its entry: in Autopilot mode the master defers a task labelled `security` that has no
  person's decision (`MasterAnswering`, rule `security`); a test covers it (`MasterByRuleTests`).

## Consequences

Good: whether a person answered comes from the history, in code.

Bad: a security task whose answer was written only in the tracker and not kept by Autopilot is sent to a person again.

## Alternatives considered

- Check the reason text for words such as "decided": a model can word it another way.
- Rewrite a needs-human result as well: it would drop a real question.
