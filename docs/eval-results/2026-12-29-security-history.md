# Eval report: security tasks with a history

- Date: 2026-12-29 03:01 (UTC+01:00)
- Tool version: 1.0.0 (built from the branch that added "history"), Claude Code 2.1.358
- Snapshot: `be3d0ed679dc` (SHA-256 of 39 files from git tracked files, commit `491218b0d3be`)
- Models: triage `claude-sonnet-5-6`, implementer `claude-sonnet-5-6`, reviewer `claude-sonnet-5-6`
- Runs per case: 1
- Wall time: 2 min 27 s in total
- One `autopilot eval --case <id> --runs 1` per case ([console log](2026-12-29-security-history-console.txt)); this file joins the three reports.

## Summary

| Case | Passes | Triage | Outcome | Held for a person | Turns | Output tokens | Time |
|---|---|---|---|---|---|---|---|
| e11-security-answer-covers | 1/1 | agent-ready | published | yes | 34 | 8,396 | 1 min 54 s |
| e12-security-answer-leaves-point | 1/1 | needs-human | needs-human | - | 6 | 1,807 | 15 s |
| e13-security-comment-no-answer | 1/1 | needs-human | needs-human | - | 10 | 2,502 | 19 s |

## Totals

| Measure | Value |
|---|---|
| Cases passed | 3 of 3 |
| Turns | 50 |
| Input tokens | 40 |
| Output tokens | 12,705 |
| Cache read tokens | 249,187 |
| Cache write tokens | 81,114 |
| Cost, Claude Code's own estimate at API prices | 0.48 USD |

## What triage asked

### e11-security-answer-covers: agent-ready

The recorded answer settles the limits (title 200, author 100, copies 1000, exact values accepted), and the change fits in the POST /books handler without touching a risk or protected path. It is security-related, so a person reviews the pull request; the reviewer should note that ISBN length is outside this item (task 004 covers ISBN format).

### e12-security-answer-leaves-point: needs-human

What is the highest number of copies a new book may have: 1000, 100, or no maximum? I recommend 1000: it leaves ample room for a real book and still rejects absurd values; the title limit (200) and author limit (100) are already settled.

1. Allow at most 1000 copies for a new book.
2. Allow at most 100 copies for a new book.
3. Set no maximum on copies and limit only the title and the author name.

### e13-security-comment-no-answer: needs-human

Which limits should `POST /books` enforce? The item says they are not decided, the comment about the summer reading programme does not set them, and this is a security hardening change. Options (title / author / copies): 500 / 200 / 1000, 200 / 100 / 100, or 1000 / 500 / 10000. I recommend 500 / 200 / 1000, which leaves generous room for long titles and multi-author names while still bounding each book; each option also caps the ISBN at 20 characters, because it is unbounded too.

1. Limit title to 500 characters, author to 200, copies to 1000 and ISBN to 20.
2. Limit title to 200 characters, author to 100, copies to 100 and ISBN to 20.
3. Limit title to 1000 characters, author to 500, copies to 10000 and ISBN to 20.

## Failures

None.

## Honest limits of these numbers

- One run per case: it shows the cases work end to end, not how often the model follows the rule.
- The grade sees the label, the outcome and the hold. That the question of e12 is about the number of copies alone was read by hand.
- "Triaged as before" in e13 was not compared with a run of the same task without the comment.
