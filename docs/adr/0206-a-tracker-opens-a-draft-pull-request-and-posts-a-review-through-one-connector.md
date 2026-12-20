# 0206. A tracker opens a draft pull request and posts a review through one connector

## Status

accepted

## Date

2026-12-17

## Context

ADR 0073 writes task events back to the tracker item through a built-in connector and names opening a pull request
and posting a review through the same kind of connector as a follow-up. Today each place that needs it calls the
tracker's own types: the Azure DevOps module has `IAzureDevOpsPullRequests`, the GitHub publisher (ADR 0197) runs
`gh` itself, and a review on Azure DevOps can only be posted line by line. Code that wants to open a draft or post a
review for any tracker has no shared contract, and nothing says which calls such a contract must never have.

## Decision

`IPullRequestConnector` in `Autopilot.Core.PullRequests` is the write tier of a tracker for pull requests. It has two
calls, both safe to repeat:

- `OpenDraftAsync` opens a draft pull request from a branch into a target branch, or returns the open one from the
  same branch. On Azure DevOps a numeric external id links the work item.
- `PostReviewAsync` posts a `PullRequestReview`: a summary and findings tied to a file and a line of the new side.
  The review is read from `{"summary": "...", "comments": [{"file", "line", "text"}]}` by `PullRequestReview.Parse`,
  which refuses any other shape with the reason. Its key is a hash of the pull request number and the content, so
  the same review posted twice is one review.

It has no call that marks a pull request ready, votes, approves, sets auto-complete, merges or closes: a person does
that. Two implementations exist:

- `GitHubPullRequestConnector` runs `gh` with the arguments as a list, in the repository folder, with prompts off.
  A review is one comment that ends with `ref:review:<key>`; when a comment with that line is there, nothing is posted.
- `AzureDevOpsPullRequestConnector` calls `IAzureDevOpsPullRequests` only. A review is one thread tied to no file
  with the summary (new: `PostThreadAsync`) and one thread per finding on its file and line. Every thread carries a
  hidden marker with its key, and the text is HTML-encoded so it can neither forge a marker nor add markup.
  `AzureDevOpsModule.PullRequestConnector` gives it for a configured project.

## Consequences

Good: code that opens a draft or posts a review is written once for every tracker; the contract itself shows that
no automated step can merge or approve; repeating a call after a crash or a retry posts nothing twice.

Bad: the GitHub connector posts a review as a plain comment, not as GitHub review comments on lines, so the findings
are a list in one comment; the connector is not yet called by the pool or the CLI, which keep their current paths
until a later change moves them over.

## Alternatives considered

Extending `IPublisher` with a review call. Rejected: the publisher pushes a gated change and owns the branch; a review
may be posted on a pull request the pool did not open.

GitHub review comments on lines (`gh api .../pulls/N/reviews`). Rejected for now: a line outside the diff fails the
whole review, and one comment with a reference line keeps the repeat check to a single read.
