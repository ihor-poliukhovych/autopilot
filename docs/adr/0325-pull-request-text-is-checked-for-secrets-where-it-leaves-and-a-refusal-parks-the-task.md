# 0325. Pull request text is checked for secrets where it leaves, and a refusal parks the task

## Status

accepted

## Date

2026-12-29

## Context

The text of a pull request holds the task text, the agent's summary, doubts and reviewer notes. The secret check of the gate reads
only the diff, and the leak check of auto-merge runs after the pull request exists. In a public repository a copied token is public
at once. The write-back to a tracker already refuses such text (ADR 0073).

A first version used the key/value rule of `SecretRedactor`. That rule refuses ordinary text: reviewer findings always have the form
`src/Auth/TokenService.cs:42: text`, and `cancellationToken: ct` or `Password: required` are prose, not secrets. A refusal was also
handled as a failure of the agent, so an unattended pool could build again and meet the same refusal.

## Decision

- **One check, `PublishedText`, where the text leaves.** It runs in `GitHubPublisher` (title and body, before the push, and again right
  before `gh` gets the arguments and the body file), in `GitHubPullRequestConnector` (draft and review), in `AzureDevOpsPublisher`
  (before the push), in `AzureDevOpsPullRequests` and in `AzureDevOpsClient` (every create, update and thread call). So the review
  comment posted from the site (`UiBackend.PostAsync`, `DiffLineOperations`), the review file (`ReviewLine.File` and `Text`) and
  `autopilot ado pr create` all pass the same calls. `ado pr create` also checks before any request, in a dry run too.
- **What is not covered.** Other code that sends text to `gh` does not call the check: the knowledge base pull request
  (`GhKbPullRequests`), the integration pull request (`IntegrationService`) and the replies to pull request feedback
  (`PrFeedbackGateway`). Their text is built from ids, branch names and fixed wording; the knowledge base description is not
  covered by this record and was not read for it. A caller that sends the agent's text to a pull request must call `PublishedText`.
- **A narrower rule than `SecretRedactor`, which stays as it is for its other users.** `PublishedText` refuses a private key block,
  a URL with `user:pass@` (the user name may be empty, `redis://:pass@host`), a token of a known form (GitHub, AWS, JWT, Slack, `sk-`,
  Stripe, Google, npm, an Azure DevOps token), an authorization header whose value has a scheme word (`Bearer`, `Basic`, ...) or a
  digit and is not a file or a path, and a key such as `password`, `secret`, `token` or `api_key` directly before `:` or `=` whose
  value looks like a secret (7 or more characters, a letter and a digit or symbol, no blank, not a file name with a known extension,
  not the name of a hash such as `SHA256-hashed` or `HMAC-SHA256`). Markdown marks, closing brackets and the full stop or `!` at the
  end of the value are not part of it (`Password: **required**`, `token: request.Token!`), and Markdown around the key or the value
  does not hide a secret (`**Password:** x`, `` `password`: x ``, `password: **hunter2**`). A file reference such as
  `TokenService.cs:42:`, `cancellationToken: ct`, `Password: required`, `Authorization: src/Api/AuthPolicies.cs:12`,
  `PublicKeyToken=b77a5c561934e089` and a placeholder such as `[REDACTED:token]` pass. A value that starts with `$`, `%`, `(`, `<` or
  `{` is read as a variable or an expression and passes, so a password that starts with one of them is not found.
- **The text is never changed.** It is published byte for byte or refused; the redacted copy is not substituted.
- **The reason names the part** (pull request title, body or description, review summary, review comment) **and the kind of secret,
  never the value.** `PublishResult.Refused` carries the refusal. The task history shows it (`Publishing refused: ...` with the
  reason) and no draft line: `TaskHistoryPublisher` wraps the whole chain (local, then GitHub or Azure DevOps), so it sees the final
  result and not the local publisher's success. An ordinary remote failure therefore leaves no draft line either, although the local
  bundle exists. The pool park shows the reason too.
- **A refusal parks the task at once.** The pipeline returns the failure with `ImplementResult.PublishRefusedReason`; the pool parks
  it with `ParkCode.PublishRefused` (needs a person, never put back by the re-check), counts no failure, uses no retry and asks no
  master.
- **The way out.** The secret is often in the agent's own summary or review, which the checkpoint of the run and the gated record
  (`gated.json`, with the approved review) would restore, also as a delta attempt that changes no file. A refusal therefore deletes
  both, so a new attempt after the person put the task back writes the summary and the review again. A secret in the task text
  is taken out of the task text.
- **A stored draft.** `publish` (DraftPublishing) sends the saved `PULL_REQUEST.md`, so its refusal names that file: take the
  secret out of it (and out of the task title) and run `publish` again. Correcting the task text would not change the saved file.
  A task whose run was refused is not a local draft (its outcome is not "published"), so `publish` does not take it.

## Consequences

Good: a secret in the pull request text never reaches `gh`, its body file or the Azure DevOps request, and the refusal comes before
the push. Ordinary findings and prose are published unchanged.

Bad: a secret that has no known form and sits in a value that looks like a word (for example a password of letters only) is not
found; the gate's diff check and the auto-merge leak check stay as they were. A text that holds a real-looking value in a key/value
pair, such as a test password, is refused and needs a person to rewrite it. The local bundle of a refused run still holds the text.

## Alternatives considered

- Mask the secret with `SecretRedactor` and publish the rest: the key/value rule rewrites file references and prose, and a silent
  change of the text is worse than a stated refusal.
- Count the refusal as a failure with a retry: the retry builds the same text and fails again.
- Check only in the pipeline: the site comment, `ado pr create` and a stored draft would stay open.
