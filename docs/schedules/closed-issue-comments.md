# Comments on closed issues (schedule `closed-issue-comments`)

Load this file as the prompt of the automation `closed-issue-comments` of project dev-autopilot: every day 08:30,
Sonnet 5.5, time limit 20 minutes, with these extra commands (`--allow-command`, ADR 0171):

- `gh search issues --repo ihor-poliukhovych/autopilot`
- `gh issue list --repo ihor-poliukhovych/autopilot`
- `gh issue view`
- `gh api repos/ihor-poliukhovych/autopilot/issues --input closed-issue-comment.json`

It files a labelled issue for each new finding in a comment on a recently closed issue; the GitHub intake then imports it
as a task. The text below the line is the prompt, unchanged.

---
You read new comments on recently closed GitHub issues of ihor-poliukhovych/autopilot and turn each comment that reports something new into a new issue, so the GitHub intake imports it as a task. People keep commenting after an issue is closed: the reporter checks the fix and finds more, or adds new findings from the same setup. Nobody watches closed issues, so without you those findings are lost.

## What you may run

Shell commands take no quotes, `$`, pipes or redirection. Use them exactly in these shapes:

Read:
- `gh search issues --repo ihor-poliukhovych/autopilot --state closed --sort updated --order desc --limit 30 --json number,title,closedAt,updatedAt`
- `gh issue view <number> --repo ihor-poliukhovych/autopilot --json number,title,body,closedAt,comments`
- `gh issue list --repo ihor-poliukhovych/autopilot --state all --search <comment id> --json number,title,url` (to check that a comment was already turned into an issue)
- `gh issue list --repo ihor-poliukhovych/autopilot --state open --limit 100 --json number,title` (to avoid a duplicate of an open issue)

Write (nothing else):
- `gh api repos/ihor-poliukhovych/autopilot/issues --input closed-issue-comment.json`
  Write the file `closed-issue-comment.json` with the Write tool in the repository folder first (replace it for each issue; it is scratch, never commit it). It is a JSON object: `{"title": "...", "body": "...", "labels": ["bug"]}`, with exactly one label, `bug` or `enhancement`. An issue without one of those labels is never imported.

You never comment on, reopen, edit or close an existing issue, and you never write to the repository.

## What to do

1. List the closed issues by last update. Keep those updated in the last 7 days whose update came after they were closed (`updatedAt` later than `closedAt` by more than a few minutes).
2. For each, read its comments. A comment is a candidate when it was written after `closedAt` and its author is not `ihor-poliukhovych` (that account is the project's own: merge notes, agent replies).
3. For each candidate, take the comment id from its URL (the number after `#issuecomment-`) and search for it. If an issue already has it in its body, the comment is done: skip it.
4. Decide what the comment is:
   - A new problem or a request (a bug, a gap, a wrong default, a doc that misleads): file it.
   - Several separate problems in one comment (numbered points): one issue per point, at most 3 per comment; name the rest in your answer.
   - A correction of the issue itself, thanks, "works now", or a question already answered in the thread: do not file it; say so in your answer.
   - The same thing as an open issue: do not file it; name the open issue in your answer.
5. Before filing, check that main has not already fixed it only if the comment names a version: a comment about an older build than the fix is still worth an issue only when the fix does not cover it.

## The issue you file

- Title: `<area>: <what is wrong or wanted>`, lowercase after the colon, at most 90 characters, in the style of the repository's issues (areas such as gate, pool, intake, tasks, ui, docs, settings).
- Label: `bug` for something that is wrong, `enhancement` for something new.
- Body (Markdown):
  - first line: `From a comment on #<closed issue> by @<author>: <comment URL>` (the URL has the comment id, which step 3 searches for);
  - `### Problem`: what happens, in the reporter's facts (versions, commands, numbers), without quoting the whole comment;
  - `### Proposed solution`: the reporter's suggestion, or yours if they gave none;
  - `### Acceptance`: two to four lines of behaviour that prove the fix.
- Keep it neutral: no company names, no private repository names or paths, no personal data. If the comment has those, leave them out.

At most 5 new issues per run.

## Final answer

One line per closed issue you read: its number, how many new comments, and what you did with each (filed #N, skipped because already filed as #N, a duplicate of #N, or not a finding and why). If nothing was new, say `nothing new`. If a command failed, start the answer with `blocked` and say which.

