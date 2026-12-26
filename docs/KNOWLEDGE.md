# Knowledge page: system pages and starter entries

The Knowledge page (tree, reader, editor, search, proposals) shows two more things that every project has from the start, so the page is never empty and a person can see what the agents are told.

## Project skill

One markdown text per project that says how to work on it: who decides what, decisions already taken, what needs a person's confirmation first, known pitfalls, conventions. **Every agent Autopilot starts for the project gets it** in its system prompt: triage, spec, implementer, red test, reviewers, review guide, pool master, research, knowledge keeper, Ask and scheduled prompts (decision record 0104).

- Read and edit it on the Knowledge page, in the **Project skill** row above the list. A save acts from the next agent run.
- It is kept next to the project settings (`project-skill.md` in the workspace project folder, or `.autopilot/`), not under `docs/knowledge`: nothing is committed or pushed, and an agent cannot write it.
- It is context, not permission. At most 20,000 characters; a text that looks like it holds a token, key or password is refused.
- A change can be proposed with the target path `project-skill` (`NewEntry`: the whole text, for a project without one; `ChangeEntry`: a unified diff). It applies when a person accepts it.
- Each run's `system-prompt.md` shows what the agent got.

API: `GET` and `PUT /api/projects/{key}/kb/project-skill` (`text`, `version`; empty text removes it).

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

## Where a change goes: the kb/updates branch and one draft pull request

Saving or deleting an entry, accepting a proposal and New, Edit, Supersede and Delete on the Decisions page do not leave loose files in the project folder (decision record 0030). The change is written on a separate branch, in its own worktree under the project's data folder, so the project's checked-out branch and the base branch are never touched.

- The branch is named by the project's branch template for the work item `kb/updates` (with the default template: `autopilot/kb/updates`) and is cut from the project's base branch.
- Each save is one commit with the title `docs(kb): ...` under the git identity configured for the repository (`user.name`, `user.email`). The branch is pushed, never forced.
- The project's publisher opens ONE draft pull request for it, with the title from the project's PR title template (default `[autopilot] Knowledge base updates`), or updates its description with the list of changed files. GitHub projects use `gh`; Azure DevOps projects use the publisher module. With the project's `publisher.draft` set to `false` (default `true`, ADR 0157) it is a normal pull request instead of a draft. Autopilot never marks it ready and never merges it.
- The Knowledge tree and the Decisions list show the pending files as "Pending in PR #N" and read them from the branch, so a person can keep editing them. Agents read the committed base branch, so a change acts after the merge.
- When the base branch moves on, it is merged into the branch on the next save; once the pull request is merged (also by squash) nothing is pending and the next save opens a new pull request.
- A project without the remote `origin`, or without a publisher, keeps today's behaviour: the files are written in the project folder as uncommitted changes and the response and the Decisions page list the changed files.

The write endpoints answer with the usual result plus `update`: `{ mode: "pull-request", branch, number, url, files, commit }` or `{ mode: "working-tree", files }`. The read endpoints (`kb/tree`, `kb/entry`, `kb/search`, `decisions`, `decisions/record`) add `pending` (`branch`, `number`, `url`, `files`, or null).

## Keeping the knowledge in the workspace instead

With `"kb": { "storage": "workspace" }` (Settings, Context and skills, "Where knowledge is kept") a project keeps its entries in `<project data folder>/kb/docs/knowledge/...` (decision record 0118). Saving an entry or accepting a proposal writes the file at once; nothing is committed or pushed and no pull request is opened, and the save button says "Save" instead of "Save and open a pull request". Agents are given these entries next to the repository's (prompt, `kb_search`, `kb_list`, `kb_read`); at the same path the workspace entry wins. Proposals still apply only after a person accepts them. Decision records stay in the repository. The write endpoints answer with `update: { mode: "workspace", files }`, and `kb/tree` carries `storage: { storage, saveLabel }`. Changing the setting does not move entries.

An auto-accepted code style rule (decision record 0119) is also kept in this store, and the store is then read for a repository project too.

## The workspace home folder

Rules, skills and notes that apply to every project live in one folder of the Autopilot workspace (decision record 0129).

- **Where:** `home/` inside the workspace folder, by default `~/.autopilot/home/` (`AUTOPILOT_WORKSPACE` moves the workspace and the folder with it). There is no setting for another path; an external `home.path` is left for a later task.
- **What is read:** the index file (`AGENTS.md`, else `CLAUDE.md`) and the `knowledge/` folder, with the same layout and front matter as a project's knowledge folder (`rules/`, `skills/`, `glossary/`, `context/`). Nothing else in the folder is read, and links are skipped. A missing folder means no home entries; a folder that cannot be read is skipped with a warning and never fails a run (`autopilot doctor` warns too).
- **Override order:** home entries get a `home/` path prefix and come after the project's own entries (repository, workspace store, repository assets). A project entry at the same relative path wins: `docs/knowledge/rules/x.md` over `home/rules/x.md`. The prompt budget counts project entries first. The prompt shows the home entries under their own heading with a content hash, so the prompt log tells which home content a run saw.
- **Opt out:** `"home": false` in a project's settings leaves the home folder out of that project's prompts.
- **Read only for agents:** agents read the folder like any other knowledge source; the tool policy denies their writes into it (`Write`, `Edit` and shell commands that name it). Only a person changes it.

### The Workspace group on the Knowledge page

Next to **System**, a **Workspace** group lists the home entries. Open, it shows the folder they come from and the content hash of all of them (the same hash the prompt shows), or the warning when the folder cannot be read. The group is shown when the folder has entries or a warning, and for every project, also one with `"home": false`: the folder belongs to Autopilot, not to the project. Its entries are edited and deleted there like project entries, but saved straight to their files in the home folder: no branch and no pull request, and the entry's bar says so. New entries are added as files in `home/knowledge/`.

"What the agents get" lists the home entries after the project's, marked *workspace home folder*, with the folder and hash above the tables. For a project with `"home": false` it says the folder is left out and lists none of them.

API: `kb/tree` carries `workspace: { folder, exists, hash, warning, entries }`. `GET`, `PUT` and `DELETE .../kb/entry` take `home/...` paths: `home/AGENTS.md` (or `CLAUDE.md`) is the index file, any other `home/<path>.md` is `knowledge/<path>.md` in the folder. `GET` also returns `home: { folder, file, hash }`.

## A knowledge folder of your choice (`kb.folder`)

A project can read one more folder on your computer (decision record 0274, which extends 0129). Set `kb.folder` to a full path in Settings, Context and skills, "Your knowledge folder". A folder that does not exist yet is accepted. Refused:

- network paths (`\\server\share`, `//server/share`) and device paths (`\\?\`, `\\.\`);
- a drive or filesystem root;
- the workspace home folder, a folder inside it or a folder that contains it;
- on a settings save: the repository or a folder inside it, and a folder that contains the repository, its default worktree folder or the project's data folder. A hand-edited `autopilot.json` is not checked for these before a run.

What is read and who gets it:

- **Read:** `.md` files and subfolders at every depth, links skipped, with the same front matter as other entries. Entries get the path prefix `folder/`.
- **Order:** project entries, then folder entries, then home entries. At the same override key the project wins over the folder, and the folder over home. One token budget counts them in that order. The prompt lists them under "Knowledge folder" with a content hash.
- **What a pipeline agent gets:** the text of an entry only when it is `always: true` or matches the agent's role (a tag or a `roles:` entry) and fits the token budget. Otherwise it gets only an index line (nothing when `roles:` names other roles), and it cannot open the file: the file is outside its worktree and pipeline agents have no kb tools. A skill is never given in full, only by name; a decision record that is not chosen is listed by name, for triage, the implementer and the reviewer only. Mark what every agent must read with `always: true`. `kb_search` and `kb_read` serve the Ask box.
- **Empty files** (no text, 0 bytes included) are shown on the Knowledge page with an "empty" mark and are never given to agents (prompt, `kb_search`, `kb_read`). A subfolder with no `.md` file is shown as empty.
- **Read only:** the tool policy of pipeline runs and scheduled prompts denies agent writes into the folder, also through a schedule's extra write folder. It checks path arguments and the words of a command line, not what a program writes on its own. The page cannot edit the folder. Edit the files in your own editor and reload the page; the folder is read fresh on every request.
- **Missing or unreadable:** a warning on the Knowledge page, in the run log and in `autopilot doctor`; runs go on without it.
- **API:** `kb/tree` carries `folder: { path, exists, hash, warning, count, nodes }` only when the setting is set. `GET .../kb/entry?path=folder/...` reads an entry; POST, PUT and DELETE answer 400. `POST .../kb/folder-check` with `{ "path": ... }` checks a path for the Settings hint (names and sizes only, at most 20,000 files and folders).
