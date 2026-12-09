# 0137. A triaged task gets one tracker comment with the understanding, the plan and how to test

## Status

accepted

## Date

2026-12-09

## Context

After triage a person who looks at the tracker item should read how the task was understood, what is planned and how it will be
checked. Until now the Azure DevOps connector posted a fixed triage comment (verdict, reason, criteria, risk, a sentence about an
agent) whose text, language and presence could not be set, and the `triaged` event of `sync.writeBack` carried only the verdict and
the risk. The two overlapped, and the fixed comment always said that a tool wrote it.

## Decision

1. The triage result gets three optional fields: `understanding` (text), `plan` (short list) and `testing` (short list). They are
   read by the output parser and listed in `triage.schema.json`. The triage prompt is not changed by this record. A result without
   them is shown with fallbacks: the reason of an agent-ready item is the understanding, the titles of the slice plan are the plan,
   the acceptance tests (then the acceptance criteria) are how to test. A needs-human result carries its question (the reason)
   instead of a plan.
2. The `triaged` event of the event log stores `understanding`, `plan`, `testing`, `acceptance` and `reason`. Its identity is the
   verdict, the hash of the task text and a hash of what a person reads, so the same result is recorded once and a changed result is a
   new event, hence one new comment.
3. `sync.writeBack` gets the placeholders `{understanding}`, `{plan}`, `{testing}`, `{acceptance}`, `{verdict}` and `{risk}`; a
   list becomes one line, so one paragraph in the tracker, per item. It gets three settings: `language` (`en` default, `pl`, `ru`,
   `uk`; the language of the built-in text), `signature` (`none` default, or one first line) and `onlyVerdict` (`agent-ready`,
   `needs-human` or `both`, default both). An empty `events.triaged` rule writes the built-in text:
   "How we understand the task / What we plan to do / How to test", in the configured language. A rule that sets only a tag or a
   state writes no comment.
4. A `triaged` comment carries no "Written by Autopilot" line. Its only mark is the small `ref:event:<key>` line that makes a retry
   idempotent; the connector also treats a comment with such a line as its own, so it is not read back as a person's comment.
   Other events keep their header.
5. The connector's current credentials are used; there is no new write identity.
6. Migration: a project whose settings have no `sync.writeBack` block keeps the old fixed triage comment unchanged. A project that
   has the block (`mode: off` included, found by `ConfigLoader.Parse`) no longer gets the fixed comment: the `triaged` rule writes
   the comment, or nothing does under `off`. The triage tag and state of the connector are not part of the comment and stay.
7. Relation to the final comment (ADR 0138): `sync.writeBack.language` and `sync.writeBack.signature` are the settings of the
   `triaged` comment only; `sync.writeBack.finalComment.language` and `.signature` are those of the final comment on `released`.
   They are separate on purpose and do not inherit from each other. Both comments use the same unsigned-comment mechanism of the
   connector (`TrackerWriteBackAction.Signed`): a comment without a signature has no "Written by Autopilot" line. The `{testing}`
   placeholder is shared: for `triaged` it is how to test (one line per item), for `released` it is the tests that proved the change.
8. A failed write never fails triage: it stays in the outbox and is retried, as for every write-back. `preview` stores the rendered
   text on the task history and sends nothing.

## Consequences

Good: one place decides the text, the language and whether a comment is written; the comment reads as written for people; a rerun
or restart adds nothing.

Bad: until the triage prompt asks for the three fields, comments use the fallbacks. Only tasks that exist in the workspace (imported
tracker items) have an event log, so an Azure DevOps source triaged without a local task, in a project with `sync.writeBack`, gets
no comment. Another language needs a code change. The `signature` setting applies to `triaged` only.

## Alternatives considered

Keep the fixed comment and add a switch: leaves two texts that overlap. Write as a separate write identity: out of scope by
decision of the owner. Change the triage prompt now: left for a separate change.
