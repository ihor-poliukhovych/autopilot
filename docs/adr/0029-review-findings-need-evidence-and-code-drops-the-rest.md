# 0029. Review findings need evidence, and code drops the rest

## Status

accepted

## Date

2026-12-03

## Context

Task 203. The main problem of automated review is false positives: a pile of low-value comments
("consider renaming this variable", "possible null value here", "unused import?") that people learn to
ignore, which then hides the one real finding. The reviewer returned a verdict and plain-string findings,
and nothing checked what a finding said. The same applies to the second-opinion reviewer.

## Decision

The reviewer's findings are structured data checked against a schema: `severity` (blocker, major, minor),
`file`, `line`, `text`, `scenario` (the concrete failing case) or `ruleId` (the violated rule), and `fix`.
An answer that does not match the schema (a finding as plain text, an unknown severity) is asked for once
more; if the second answer is invalid too there is no verdict, and the gate rejects a change without one.

Code, not the prompt, then filters the findings of a round (`ReviewFindingFilter`):

- a finding without file and line, a fix, or a scenario or rule id is dropped;
- a finding with no rule id whose text is style-only (naming, unused imports, formatting, missing comments)
  is dropped, because linters and analyzers cover it;
- a blocker or major finding with speculative wording ("possible", "might", "consider") is dropped;
- repeats are merged: the same file and words in one round count once, and a finding that comes again in a
  later round is kept once and marked "Still open from an earlier round";
- at most 5 blocker or major findings count per round, the most serious first; minor findings go into one note.

The same evidence rules apply to the second opinion. The prompts of both reviewers say what linters cover
and ask for the evidence fields.

The verdict is the model's own and code never changes it: a `request-changes` still rejects at the merge gate,
even when code dropped all its findings. The dropped findings, with the reason for each, are shown in
`REJECTED.md` (section "Reviewer findings dropped by code"), in the rejection message and in the draft, so
that the rejection can be understood and the reviewer measured. Relaxing when the gate rejects is a
separate decision of the owner.

## Consequences

Good: style-only, speculative and unevidenced findings no longer reach the implementer or the person, and a
real defect is easier to see. The checks are plain code with tests on saved reviewer output.

Bad: the style and speculation checks are word lists, so they can drop a real defect that is phrased that way
(a rule id keeps a finding). A reviewer that returns a verdict with all findings dropped still blocks, so a
person must read the dropped list to see why. The prompts changed, and no model eval ran on them yet.

Not done, to be reported as follow-ups: the independent judge step, the reproduction check, precision per
rule and per role in Insights, the "not a problem" feedback, tier-aware strictness, an eval run on saved
reviews with known false positives, and the per-hunk reviewer of #24.

## Alternatives considered

Dropping findings only in the prompt: a model can ignore it, and nothing can be tested. Letting an approval
override a request-changes whose findings were all dropped: it relaxes when the gate rejects, which the
owner kept out of this task.
