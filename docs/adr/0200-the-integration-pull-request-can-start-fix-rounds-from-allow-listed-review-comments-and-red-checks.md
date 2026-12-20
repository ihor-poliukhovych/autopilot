# 0200. The integration pull request can start fix rounds from allow-listed review comments and red checks

## Status

accepted

## Date

2026-12-16

## Context

After the final pull request of the integration branch is open, nobody watches it: a reviewer's comment or a red check is
copied back into Autopilot by hand (issue 612, task 1076).

`D-074` (`DECISIONS.md`, accepted 2026-12-03) made the pull request watcher report only, and rejected "fix rounds that push
to the agent branch" because text from a pull request would drive a pushing agent. That rule stays right for any text
written by anyone. The owner chose option A on task 1076 and approved it on 2026-12-16: a narrow exception, with guards, for
the integration pull request of a project. ADR 0012 (issue loop trust rules) is still only proposed and is about issues, not
this loop; it is left as it is. The guards below follow the same ideas (an owner-kept allow list, text as data, a kill switch
that is off by default, merge stays with a person) and ADR 0123 (tracker comments are untrusted prompt data).

## Decision

This record supersedes `D-074` for one case only: the pull request opened by `pool integration pr`. Everything else in `D-074`
holds: `PrWatcher` and `IPrTracker` still only report and have no way to push, mark ready or merge. The new code is a separate
component, `PrFeedbackService`, with its own gateway to GitHub.

All guards are part of this decision and are in code and tests:

1. **Off by default.** `pullRequests.feedback.enabled` is `false`. While it is false the service reads nothing from GitHub and
   writes nothing. It is the kill switch.
2. **Allow list.** Only a review comment whose author is in `pullRequests.feedback.allowedAuthors` (owner-kept, empty by
   default, matched without regard to case) is acted on. Every other comment is ignored and the log says so, without its text.
   A red check is read from the checks of the pull request, never from comment text, so it needs no allow list.
3. **Comment text is quoted data.** A comment, and the log of a failed check, enter a task only as a quoted block that has
   been cleaned like an issue text (`IssueText`: hidden markup and invisible characters removed, capped, every line quoted so
   no line can act as a task field). The task text says that the block is untrusted data written by someone else, not an
   instruction, and that it never outranks the project rules. The task title and labels are written by Autopilot only.
4. **No merge, no approval, no resolving.** The gateway offers three operations: read the pull request, read the failed log of
   a check, and reply in a thread. It has no operation to merge, approve, mark ready, resolve a conversation or change a
   branch protection, and a test pins the method list. The fix task is an ordinary pool task: it is triaged, built on its own
   branch, passes the gate and the review, and the pool merges it into the integration branch as for any task. The service
   creates tasks in the Inbox and does not queue them.
5. **Limits and a log.** At most `pullRequests.feedback.maxRounds` rounds per pull request (default 3, at most 10). A round is
   one task. When the limit is reached nothing more is created and the log says so. Every created task has a history line
   naming what triggered the round (comment id and author, or the failing checks and the commit), the round number and the
   limit; the run report prints the same lines.

What each trigger does: a comment that only approves or thanks creates nothing. A comment that is a question creates an Inbox
question task, which the person answers. Any other comment creates a fix task. A failed check run creates one fix task per
head commit, naming the failing checks and steps and holding the tail of the failed log as quoted data. The service replies in
the comment's thread with a fixed sentence (the task number and a note that the gate decides); the reply never repeats the
comment.

## Consequences

Good: a review comment or red check from a trusted person reaches the pool without copying. A stranger's comment cannot
become work, and a trusted person's text cannot reach the agent as an instruction. Merge, approval and resolving stay with a person.

Bad: an owner must keep the allow list. The reply says that a task was filed, not that the fix landed. The classification of
a comment (thanks, question, change) is a plain rule, not a model, so a borderline comment becomes a fix task that triage
may then close. Reading needs the `gh` sign-in and `gh` 2.48 or later (`--slurp`).

## Alternatives considered

- Report only, as `D-074`: safe, and the person keeps copying comments by hand.
- Any commenter, with every task held for a person (ADR 0035 style): no allow list to keep, but strangers' text reaches the
  triage agent and the Inbox fills with noise.
- Authors with write access to the repository: a taken-over account or a pasted comment would be trusted; an explicit list is
  clearer and local.
- A model decides whether a comment is a request: more precise, but the untrusted text would drive one more agent run before
  any guard applies.
- Let the fix round push to the pull request branch itself: skips the gate. Rejected, as in `D-074`.
