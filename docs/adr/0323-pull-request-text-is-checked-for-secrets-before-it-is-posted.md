# 0323. Pull request text is checked for secrets before it is posted

## Status

accepted

## Date

2026-12-29

## Context

The title and body of a pull request hold the task text, the agent's summary, doubts and reviewer notes. The secret check
of the gate reads only the diff, and the leak check of auto-merge runs after the pull request exists. In a public
repository a copied token is public at once. The tracker write-back already refuses such text (ADR 0073).

## Decision

Before a pull request is created or edited, and before a review comment is posted, its text is checked with the rule of
the tracker write-back (`WriteBackTemplate.HoldsSecret`, which uses `SecretRedactor`): a token, key, password, connection
string or URL with credentials. Paths, host names, e-mail addresses and URLs without credentials do not count.

The text is refused, not masked: masking would change what a person wrote without telling them. `PullRequestTextGuard`
returns a reason that names the part (title, body, description, review summary, review comment) and never the value.
It applies to `GitHubPublisher` (`PublishAsync`, `PublishDraftAsync`), `AzureDevOpsPublisher`, and both
`IPullRequestConnector` implementations (`OpenDraftAsync`, `PostReviewAsync`). The check runs before the branch is pushed,
so nothing reaches git, gh or the tracker. A publisher returns `PublishResult` with `Succeeded` false and the reason as
`Error`, which the task history shows; a connector throws `InvalidOperationException` with the reason.

## Consequences

Good: a copied secret cannot become public through a pull request; text without a secret is published byte for byte
as before.

Bad: a false match stops the publication until a person removes the string from the task text or notes.

## Alternatives considered

Masking with `SecretRedactor.Redact`: it also masks paths and host names, which pull request text holds on purpose, and
it hides the change from the person.
