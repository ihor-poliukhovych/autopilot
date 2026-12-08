# 0117. A research run reads only private folders a person approved in the workspace

## Status

accepted

## Date

2026-12-08

## Context

A research task sometimes names a folder on the person's computer that is outside the repository (notes, exports, a
sibling checkout). The tool hook denies every path outside the worktree, so the run read nothing from it and said so only
in its report. ADR 0099 says the research runs get no `ReadOnlyFolders`; that is the rule this record amends. The rest of
0099 (related projects for triage and the implementer) stays as it is.

The hook's read limit is a security rule, so the list of folders a research run may read must not be something an agent
can change. The text of a task cannot be that list: an agent can edit the text, and a proposal an agent wrote becomes a task.

## Decision

A person approves private folders per project. The approved list is a table of the workspace database
(`research_read_folders`: project, full folder path, who approved, when). It is outside every worktree and outside the
project settings, so no file tool, no shell command of any role and no pool master action can reach it. Only two things write it:
the command `autopilot workspace research-folder add|remove|list --project <key>`, and no other code path. `add` asks for
a typed "yes" at a terminal and refuses when its input is not interactive, so a shell an agent runs cannot answer it. The
research runner receives the list through a read-only interface (`IApprovedResearchFolders`) that has no way to add.

Before a research run starts, Autopilot reads the task title and body for folders outside the repository (a drive path, a
network path, `~/...`, or a path under a well-known system root). Each one must lie inside an approved folder; if one does
not, the run fails before it starts with an error that names the folder and the command that approves it. It never runs
with the source silently missing. The approved folders that contain a named path are passed as the `ReadOnlyFolders` of that run;
other approved folders are not. No other role receives an approved folder.

The tool hook is unchanged: inside a read-only folder it allows Read, Grep and Glob and denies Write, Edit and every other
write; the research role has no Bash. `add` refuses a drive or filesystem root, a folder that does not exist, and a
folder that contains or lies inside the workspace folder (the database and settings).

## Consequences

Good: a person decides which private folders an agent may read, and the decision survives edits of tasks and settings by agents.
A task that names an unapproved folder fails loudly instead of producing a report with silent gaps.

Bad: a path written in unusual form in a task (a relative path, an uncommon system root) is not recognised as a named
source, so it stays unreadable as before, and the report lists it under "Not read". Approval is per folder, not per task: the
whole approved folder is readable by every research run of that project that names a path in it.

## Alternatives considered

A list in `autopilot.json` or the repository: refused, the agent can propose changes to files there (ADR 0005 covers
settings, but a merge brings repository content). A per-task list kept in the task: refused, an agent edits task text. A
check at start that asks a person each time: refused, the same folder would be asked again for every task. Approval
through the web UI: left out of this record; it would have to use the existing person-only request guard.
