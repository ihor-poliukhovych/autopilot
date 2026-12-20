# 0246. Triage returns the acceptance tests a recorded answer removes, and code applies them

## Status

accepted

## Date

2026-12-20

## Context

A person answered a triage question with "remove the second acceptance test and move it to another task". The answer was
appended to the task text, but the acceptance list kept the test. The gate passed twice and the change was sent back as not
covering that test, the pool master wrote a note asking for it, and triage parked the task again (issue 829, task 1165).

## Decision

- `triage.schema.json` has an optional field `removedAcceptanceTests`: the numbers (1-based, as the prompt lists them) of the
  acceptance tests a recorded answer removes or moves to another task. Absent or empty means none. It is not in `required`.
- `OutputParser.ReadRemovedTests` reads it from the triage answer. It keeps only distinct numbers that exist in the task's
  list. The field is not stored in `TriageResult`; it is used once, when the triage is made.
- `triage.md` is unchanged. The triage prompt numbers the acceptance tests and `PromptLibrary` adds, under that list, the
  line that names the field, so the base prompt and its byte budget stay as they were.
- When triage returns an agent-ready result with the field set, `AutopilotPipeline.TriageOneAsync` calls the option
  `RemoveAcceptanceTests` before it stores the result. The CLI's version removes those tests from the task's list with
  `AcceptanceTestsChange` (`RemovedAcceptanceTests.Apply`), adds a line to the task text naming each removed test
  (`RemovedAcceptanceTests.Line`) and writes a task history line. The triage is then stored for the new text, so it stays current.
- The pool master's failure classification gets the removed tests and is told not to ask for them. `BuildStep` drops any
  sentence of the master's retry note that names a removed test (`RemovedAcceptanceTests.Filter`), so a note asking for it is
  never written.

## Consequences

Good: the list changes with the answer, so the gate, the reviewer and the master check only the tests that remain. No person is
needed to break the loop. The task history and the task text keep the removed test, so it is easy to undo.

Bad: the model decides which numbers an answer removes; a wrong number removes a test that should stay. The text line and the
history line make it visible, and a person can add the test again. Filtering a note by the test's text catches only a note that
quotes it; the prompt covers a paraphrase.

## Alternatives considered

- Refuse the answer until a person edits the list: rejected, it needs a person in the loop that the answer already settles.
- Make the pool master edit the list itself with `task update --remove-at`: rejected, it is a second route that agents would need
  a command for; code applying a typed field is checkable.
- Only change the prompts (tell the master to ignore a removed test): rejected, the list would still hold the test and the
  publisher would still check it.
