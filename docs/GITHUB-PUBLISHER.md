# GitHub publisher

With `modules.publisher.type` set to `github`, a task that passes the gate becomes a pull request on GitHub, one per task
([ADR 0197](adr/0197-the-github-publisher-pushes-the-task-branch-and-opens-one-pull-request-per-task-with-gh.md)).

```json
{ "modules": { "publisher": { "type": "github" } }, "publisher": { "draft": true } }
```

## What it does

1. The local bundle is written first (`PULL_REQUEST.md`, the patch, the gate report), as with every publisher.
2. The task branch (`autopilot/<n>` or your branch template) is pushed to the project's remote (`remote`, default `origin`).
   The push is never forced and runs no hooks. If the remote already has that branch name with other commits, the local branch is
   renamed to `<name>-attempt-N` and that is pushed.
3. A pull request into the base branch is opened with `gh pr create`: the title is the commit subject (your title template),
   the body is the text of `PULL_REQUEST.md`. A task from a GitHub issue starts the body with `Closes #N`.
4. `publisher.draft` (default `true`) makes it a draft; `false` opens a normal pull request.
5. If the branch already has an open pull request (a re-run of the task), its title and body are updated instead.

By default it never marks the pull request ready, approves it, merges it or sets auto-merge. A person reviews and merges.

**Opt-in auto-merge (ADR 0235).** With `publisher.autoMerge: true` (default `false`) the publisher marks the pull request ready
and runs `gh pr merge --auto --squash --delete-branch` when the change touches no `riskPaths` and no path that always needs a person (`paths.needs-person`; the changed files are the
gate's own list from git, and a change whose files are not known is not auto-merged), the task has no held assertion
changes, is not held for a person as an answered security task (`security.answered-hold`,
[ADR 0307](adr/0307-an-answered-security-task-is-agent-ready-and-its-pull-request-is-held-for-a-person.md))
or because its Python tests, or a test class that the filter of `commands.test` leaves out, were not run, or a new test failed on the base only from the environment (`evidence.tests-not-run`,
[ADR 0336](adr/0336-python-tests-in-a-dotnet-project-hold-the-change-for-a-person.md)), and no pattern of `publisher.leakPatterns` (regular expressions) matches the diff, the pull request body or a commit
message. GitHub merges it after the required checks pass; a failed check keeps it open, and the repository needs auto-merge
enabled and required checks. Any other change stays for a person, and the reason (the risk path, the held assertions, the security hold, the leak
pattern and where it matched, never the matched text) is shown on the Pool page and on the task. The task closes when the pull
request is merged, as with `closeOnMerge`.

**Before every push** ([ADR 0288](adr/0288-auto-merge-is-checked-before-every-push-of-a-branch-with-an-open-pull-request.md), also
with `publisher.autoMerge` off) the publisher looks up the open pull requests of the branch and switches auto-merge off on each one
that has it on. With the setting off it is not switched on again. A failed, timed-out or unreadable lookup (empty answer, a missing
or unexpected `autoMergeRequest`, a number that is not a number) blocks the push, and the error says why; only an explicit
`null` means auto-merge is off. Pull requests from forks with the same branch name are ignored.

**Auto-merge is bound to a commit** ([ADR 0289](adr/0289-auto-merge-is-bound-to-the-commit-it-was-decided-for.md)). The call
that turns auto-merge on names the pushed commit. The pool and the intake run switch auto-merge off again when the head of the
pull request has moved, and tell you on the task; a switch-off that fails is shown in the Inbox. A push that GitHub merges
before they look is not caught: the record says what else is not covered and which repository setting closes the gap.

**The text is checked for secrets before the push** ([ADR 0325](adr/0325-pull-request-text-is-checked-for-secrets-where-it-leaves-and-a-refusal-parks-the-task.md)).
A title, body, review summary or comment with a private key, a URL with `user:pass@`, a token of a known form or a
`password: <value>` pair (also in Markdown bold or code) is refused with a reason that names the part, never the value. A file
finding such as `src/Auth/TokenService.cs:42: text`, `cancellationToken: ct`, `PublicKeyToken=b77a5c561934e089` and `[REDACTED:token]`
are published unchanged. A refusal parks the task for a person at once and uses no retry; a new attempt writes its summary and
review again. For a draft published later (`autopilot publish`), correct the saved `PULL_REQUEST.md` of the run: that file is what
is sent. The Azure DevOps publisher, the review comments posted from the site and `autopilot ado pr create` follow the same rule.

If the push or the pull request fails, the local draft stays, the error is reported (it says when the branch was pushed) and the
task is not lost. `--no-publish` and `--source local` keep the draft local.

## Needs

- The GitHub CLI `gh`, signed in (`gh auth login`), and git able to push with that sign-in (`gh auth setup-git`).
- A git remote on github.com. No token is stored by Autopilot.

`autopilot doctor` checks both when the publisher is `github`. The project Settings page offers it too: the card "Where drafts go" has a "Push drafts as pull requests to GitHub" choice that runs the same two checks when you pick it (and with "Check again") and shows the result; saving the choice sets `modules.publisher.type` to `github`.
