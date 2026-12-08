# 0104. Every agent gets the project skill, which is kept with the project settings

## Status

proposed

## Date

2026-12-08

## Context

Each project has things an agent should always know: who decides what, decisions already taken, what needs a
person's confirmation first, known pitfalls, conventions (issue #303). Knowledge entries do not do this on their
own: only some roles get them, they share one size budget, a `skill` entry is loaded only if the agent chooses to,
and a change acts after the knowledge pull request is merged (0030).

## Decision

A project has at most one **project skill**, a markdown document of up to 20,000 characters.

- It is stored next to the project settings: `project-skill.md` in the workspace project folder, or in
  `.autopilot/` for a repository that keeps its own settings. It is not committed to the repository by Autopilot.
- It is appended to the system prompt of every agent run, in one place: `ProjectServices.CreateRunner` is the only
  code that makes a runner, and it wraps it in `ProjectSkillRunner`. A test keeps it that way.
- A person edits it on the Knowledge page. An agent can only propose a change (`targetPath` `project-skill`), which
  applies when a person accepts it.
- It is context, not permission: the block says so, and nothing in code reads it.
- A save that looks like it holds a token, key or password is refused.

## Consequences

Good: no role can be forgotten, an edit acts on the next run, nothing leaves the computer, and the file is outside
every worktree, so a task cannot change the instructions of later tasks.

Bad: it is not shared through git, so another computer needs its own copy. Every run pays for its tokens. It is one
text for all roles. Triage verdicts are not marked stale when it changes.

## Alternatives considered

- A Claude Code skill in the worktree (`.claude/skills/`): runs start with no project settings sources, the agent
  decides whether to load a skill, and the file would show up in the task's diff.
- An entry under `docs/knowledge`: shared with the team, but it waits for a merge, pushes working notes to the
  repository's remote, and an implementer can edit it. A choice to keep knowledge there or in the workspace is
  issue #306.
- Adding it in each prompt builder: the pool master, research, the keeper, Ask and scheduled prompts do not use the
  pipeline's builders, and a new role would miss it silently.
