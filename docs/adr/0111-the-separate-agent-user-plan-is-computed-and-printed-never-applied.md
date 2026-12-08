# 0111. The separate agent user's access rules are planned and printed, not applied

## Status

proposed

## Date

2026-12-08

## Context

[ADR 0109](0109-agents-and-gate-commands-run-as-a-separate-local-windows-user.md) proposes to run agents and gate
commands as a separate, non-administrator local Windows user. That user is only a boundary if its access rules are
exact: too wide and the agent reaches the person's files, too narrow and builds fail. Setting access rules is a
security change on the person's machine, so the first step is to compute the rules and show them, with nothing
applied. Autopilot has no command that creates a Windows user or changes an access list, and this record adds none.

## Decision

Autopilot gets a pure planner, `AgentUserAclPlan`, and a command `autopilot agent-user plan --sid <SID>` that prints
its result. The planner takes the workspace root, the worktrees root, the install folder, the agent user's SID, the
project keys, the person's profile folder and the main repositories. It returns these rules, one per line as
`<Allow|Deny> <Right> <path>`:

- Allow Modify on the worktrees root.
- Allow Modify on the run-folders directory of each project in the workspace (`projects/<key>/out/runs`).
- Allow Read and Execute on the install folder.
- Deny Read on each project's settings files in the workspace (`autopilot.json`, `kb-starters.json`).

The planner refuses (an error, no plan) to produce any rule on the person's profile folder, on a folder that contains
it, or on a main repository's `.git` folder or a folder that contains it. The command only reads the workspace's
project list; it does not read or change any access list, user or firewall rule, and it says so on its error stream.
Code that applies the rules is a separate decision and needs its own record.

## Consequences

Good: the owner can read exactly what would be granted before anything is, and a test pins the rules that must never
appear. The rules come from the same paths the product uses, so they cannot drift unnoticed.

Bad: the plan is not verified on a real second user; a missing right shows up only when a later step applies it. A
worktrees root inside the profile (the default is under the local application data folder) is granted below the
profile root, not on it; the agent user then needs a way to reach it (see the open questions).

## Alternatives considered

- Deny Read on the UI key: dropped. The UI key is a row (`ui.key`) in the workspace database, not a file. Moving it
  into its own file is a larger change that needs its own record. Denying the whole database would also stop the
  agent's own CLI calls (ADR 0055, ADR 0057).
- Applying the rules with `icacls` or `Set-Acl` in the same change: rejected; a wrong rule on a real machine is hard
  to undo, and the design questions below are still open.
- No planner, only documentation: rejected; a list in prose cannot be tested.

## Open questions for the owner

1. The UI key. Should it move into its own file so a Deny Read can cover it, or stay in the database?
2. The workspace database. The agent user's CLI calls need the database today (ADR 0055, ADR 0057); how should it
   reach it without reading the settings and the key?
3. Reaching the worktrees. The default worktrees root is inside the person's profile. Should it move to a shared
   folder outside the profile when the agent user is used?
4. The install folder. Should a copy of the program live outside the profile for the agent user, and who updates it?
5. Other denies. Should the plan also deny Read on other workspace files (the database, `ui.log`, notification
   settings), or is "grant only what is needed" enough because the profile is not granted at all?
6. Inheritance. The plan names folders; should applying it break inheritance on them, and should the rules be
   `ContainerInherit, ObjectInherit`?
7. Several projects. The plan covers every registered project today; should a run get rules for its own project only?
