# Knowledge page: system pages and starter entries

The Knowledge page (tree, reader, editor, search, proposals) shows two more things that every project has from the start, so the page is never empty and a person can see what the agents are told.

## System pages (generated, read only)

The **System** group is at the top of the tree. Its pages are built from the project settings and files each time they are opened. Nothing is stored, so they cannot go stale. Each page has a small *generated* chip and an *Open source* link to the page the data comes from; there is no Edit or Delete button. Their addresses start with `system/`; they are not files and the write endpoints refuse them.

| Page | What it shows |
|---|---|
| Agent roles | Triage, implementer, reviewer and pool master: the prompt in use (always the built-in one, a project has no override), model, tools, allowed commands, tool-call and time limits |
| Project commands and paths | Build, test and setup commands, writable and risk paths, gate limits, overlap mode and serial paths, merge mode, trust level |
| Pipeline | The steps of the pipeline in use and what each step may change |
| What the agents get | For each role: the system prompt, the knowledge entries chosen for it and the rule files from `context`, with estimated tokens, and the skills it can load |
| Integrations and tools | Work item source, publisher, diagnostics, GitHub intake, repository assets, Claude Code tools per role and the knowledge tools |

"What the agents get" lists what is chosen without a search. The entries a search by task text adds at run time depend on the task and are not listed.

API: `GET /api/projects/{key}/kb/tree` returns the pages as `system`; `GET .../kb/entry?path=system/<id>` returns one (`generated: true`, `source`).

## Starter entries (editable, created once)

`POST /api/projects/{key}/kb/starters` writes the starter files under `docs/knowledge`. The page calls it when it opens. Each path is recorded in `kb-starters.json` in the project's workspace folder:

- a file that already exists is never overwritten;
- an entry a person deleted does not come back;
- nothing is written by the read endpoints.

| Kind | Entries |
|---|---|
| Rules | Engineering rules, Commit and pull request rules, Forbidden words and names, Who may merge |
| Skills | How to run the tests, How to review a change; the *Add skill* button starts a new skill entry |
| Decisions | Decisions (the index), Decision template |
| Glossary | Project terms |
| Context | Project context (a template until the onboarding analysis fills it) |

Each starter has a short template and a hint line to delete once it is filled in.
