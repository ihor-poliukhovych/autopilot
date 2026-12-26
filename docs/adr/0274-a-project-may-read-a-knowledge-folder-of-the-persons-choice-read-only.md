# 0274. A project may read a knowledge folder of the person's choice, read only

## Status

accepted

## Date

2026-12-26

## Context

A person keeps a knowledge base in a folder on their own computer. Autopilot reads knowledge only from `docs/knowledge`
in the repository, the project's workspace store and the workspace home folder. ADR 0129 left an external `home.path`
for a later task. Today the person copies the files into one of those places and keeps two copies in step. Some of the
files are still empty placeholders that the person wants to see on the Knowledge page.

## Decision

This extends ADR 0129. For the per-project case it replaces the point "an external `home.path` is left for a later task".
ADR 0129 itself is not edited.

- **Setting.** `kb.folder` in `KbConfig` (`.autopilot/autopilot.json`), a string, default not set. Null, empty or
  whitespace means not set. Only a person sets it, in Settings, Context and skills; a settings save keeps it. The run
  takes it from the config Autopilot loaded at run start, never from the agent's worktree. A change to
  `.autopilot/autopilot.json` in an agent's diff stays behind the needs-a-person paths of ADR 0258.
- **Refused paths.** The value must be a fully qualified path on this computer. A network path (`\\server\share`,
  `//server/share`) or a device path (`\\?\`, `\\.\`, `\??\`) is refused from its text, before any access to disk or
  network; the scan of a config that was not validated skips it too. A drive or filesystem root is refused, and so is the
  workspace home folder, a folder inside it or a folder that contains it. These checks run wherever the config is
  validated (before a pipeline run, in `autopilot doctor`, on a settings save). The settings save and the Settings check
  also know the project, and refuse the repository folder or a folder inside it, and a folder that contains the
  repository, its default worktree folder or the project's data folder: the read-only guard would then deny the run's
  own work. A hand-edited config is not checked for these last cases before a run. A folder that does not exist is
  accepted.
- **Settings check.** `POST /kb/folder-check` with `{ "path": ... }` answers the Settings hint. It is a POST so that only
  the UI page can ask. It reads names and sizes only and stops after 20,000 files and folders, so the counts of a bigger
  folder are lower bounds.
- **Read-only guard.** `ToolPolicy.KnowledgeFolder` makes `ToolPolicyEvaluator` deny Write, Edit, MultiEdit,
  NotebookEdit and any shell command in which a word resolves to the folder or inside it, with the rules of the
  workspace home guard. Pipeline runs and scheduled prompts get it, also when a schedule's extra write folder is or
  contains the folder. The guard reads path arguments and the words of a command line: it does not see what a program
  writes on its own. It gives no read access that a run does not have already. The Knowledge page cannot write there
  either: POST, PUT and DELETE of a `folder/` entry answer 400.
- **Override order.** Prompt and kb tools get project entries first, then folder entries (path prefix `folder/`), then home
  entries. A project entry at the same override key wins over a folder entry, and a folder entry wins over a home entry.
  One `TokenBudget` counts them in that order. The prompt lists the folder entries under their own heading with a
  content hash. A pipeline agent gets the text of an entry only when it is `always: true` or matches its role (a tag
  or a `roles:` entry) and fits the token budget. Otherwise it gets only an index line (nothing when `roles:` names other roles), and it cannot open the file: it is outside the worktree
  and pipeline agents have no kb tools. A skill is never given in full, only by name; a decision record that is not
  chosen is listed by name, for triage, the implementer and the reviewer only. `kb_search` and `kb_read` serve the Ask box.
- **Empty files.** A `.md` file with no non-whitespace character (0 bytes included) is empty. It is shown on the Knowledge
  page by its file name with an "empty" mark, is not an error and gives no warning, and never reaches a prompt, the
  knowledge index, `kb_search` or `kb_read`. A file with only front matter is not empty. A subfolder without any `.md`
  file is shown as an empty folder. A folder that holds only empty files is shown, not treated as missing.
- **No cache.** The folder is read on every tree and entry request, not through the 30-second knowledge cache, so a file
  added or filled on disk shows after a reload.
- **Missing or unreadable.** The scan never throws. A missing folder, a link or an unreadable folder gives no entries and a
  warning: on the Knowledge page, in the run log through the `warn` callback, and in `autopilot doctor`. A run is never
  failed or paused by it.

## Consequences

Good: a person uses their own notes in place, with no second copy. Without the setting nothing changes.

Bad: a run's prompt depends on a folder outside the repository, so two machines can differ (the content hash in the prompt
shows it). Folder entries use part of the shared prompt budget. The path is a person's choice, so a person must check
that the folder holds nothing that should stay away from agents.

## Alternatives considered

- `kb.storage: workspace`: the location is fixed inside Autopilot's data folder.
- `~/.autopilot/home/knowledge/`: a fixed location, shared by every project.
- A symbolic link from `docs/knowledge`: the scanner skips links on purpose.
- Edit in the Knowledge page: the folder belongs to the person, and Autopilot would overwrite their files.
