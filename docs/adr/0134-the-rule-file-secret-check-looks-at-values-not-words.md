# 0134. The rule-file secret check looks at values, not words

## Status

accepted

## Date

2026-12-09

## Context

The auto setup keeps a repository's rule files off (`repoAssets` "none") when one looks like it holds a secret, because
rule files go into every prompt. It used the general `SecretRedactor`, whose key=value rule masks any value after a word
such as secret, token or password. A rule such as "Secrets: never commit them" was read as a secret, so a harmless
AGENTS.md kept the item open (issue 405). Also, the setup checklist let the auto setup's old "needs a person" decision
win over a `repoAssets` value a person set later.

## Decision

- A rule file counts as holding a secret only when the redactor finds a token, private key, connection string or
  credentials in a URL, or when a key=value pair (the redactor's key words) has a secret-shaped value: no spaces, 16 or
  more characters, with letters and digits. A timeout counts as a secret.
- `SecretRedactor` itself is unchanged; tracker write-back and error reports stay as strict as before.
- In the checklist, a "needs a person" decision of the auto setup for the repository assets item is ignored once
  `repoAssets` is not "none"; the derived state counts. Skip and where settings are read do not change.

## Consequences

Good: prose about secrets no longer blocks the rule files; a person's later choice closes the item.

Bad: a short or low-variety real password in a rule file (for example `password=hunter2`) is no longer caught by this
check. The rule file itself is still repository content a person reviews like code.

## Alternatives considered

- Change `SecretRedactor`: rejected, it also guards what leaves the computer.
- Leave the check as it was: rejected, it blocks harmless files.
