# 0105. A new project is set up from its repository

## Status

proposed

## Date

2026-12-08

## Context

After a project was added, the project checklist ("Finish setting up this project") asked a person to confirm the
naming convention, accept a Code style rule and review the repository's agent files. Most of these answers are
already in the repository: the git history shows how branches, commits and pull requests are named, a
`CONTRIBUTING.md` may state Conventional Commits, and `CLAUDE.md`, `AGENTS.md` or `.claude/rules/` hold the
team's own rules, often a code style rule too. The convention detector existed, but its result was applied only
in the add wizard, and only when its pattern was a known one; `repoAssets` stayed `none` until a person opted in
(docs/REPO-ASSETS.md). A person who adds a repository they work in trusts it, yet had to repeat what it says (issue #299; `.claude/rules/`
was not even detected, issue #307).

## Decision

Adding a project runs an auto setup (`ProjectAutoSetup`, run and stored by `ProjectAutoSetupRunner`) that:

1. Takes naming from the history when a pattern reaches 60% (merge subjects do not count; "Merged PR N: title"
   and "title (#N)" give pull request titles when the tracker gives none) and from a stated Conventional
   Commits rule in `CONTRIBUTING.md`, `AGENTS.md` or `CLAUDE.md`. Otherwise Autopilot's defaults stay, on purpose,
   with the reason. Naming a person set is kept. The add wizard and `project add --detect` use the same 60%
   threshold (before, any pattern above zero became a template), and `release/*` branches no longer count as
   task branches: a repository with release branches got agent branches named like releases.
2. Turns `repoAssets` to `rules` when the repository has rule files tracked by git, none of them looks like it
   holds a secret (the `SecretRedactor` patterns) and together they are at most 128 KB. Skills, commands and
   agents stay off (they can run scripts); MCP config and settings are never applied, as before. A file that
   looks like a secret, or rules over the size limit, are left to a person. An answer a person gave when asked
   (`project add` in a terminal) is kept, even "none".
3. Settles the "Style rule" item when the rules are on and the repository has its own code style rule
   (`.claude/rules/code-style.md` and similar): a generated rule would repeat or contradict it.

Each decision is stored with the values before and after in the project's registry settings (`autoSetup`).
The checklist marks an item done when the auto setup applied or kept a value on purpose, and open with the
reason when a person must decide. Its summary stays on the project page until a person presses OK; Undo puts
back each value the auto setup changed that no person changed since; "Analyze again" (`POST
/api/projects/{key}/auto-setup`, `autopilot project setup <key>`) runs it again from the values before.

## Consequences

Good: a new project needs a person only for what the repository does not say; the checklist shows why each
value was chosen, and every change can be undone.

Bad: rule files of a repository are on by default once it is added, so a hostile change to them steers the
agent (prompt injection, docs/REPO-ASSETS.md). The guard is the secret check, the size limit, the summary with
Undo, and that a person chose to add the repository. "Analyze again" can turn rules on that a person turned off
in Settings, since it starts from the values before the first run.

## Alternatives considered

- Keep the checklist manual and only prefill the Settings form: still one click per item, which is what people
  asked to remove.
- Generate and accept the Code style proposal automatically: it needs a paid agent run and writes into the
  repository, so it stays a person's step until the analysis can check the proposal against the repository's
  own rules (a follow-up task).
- Turn on skills too: they can run scripts, so they stay a person's choice.
