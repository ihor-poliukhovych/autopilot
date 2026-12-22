# Connect your project

A checklist. `autopilot doctor` checks each item, so you can run it after every step.

## 1. The project builds and its tests pass

- The project is a git repository, and you run the tool from its root.
- The base branch exists, as a local branch or only as a remote-tracking branch
  (`origin/<name>`). A remote-only base branch is used as it is, with a note; to track
  it locally run `git branch <name> origin/<name>`.
- There is one command that builds and one that runs the tests, and both pass on the
  base branch. The gate counts tests from report files: TRX for `dotnet test`, and JUnit XML
  or Jest/Vitest JSON for other runners, set by `gate.testReport` ([GATE.md](GATE.md#facts-the-gate-collects)).
  So a Python or JavaScript project works when its test command writes one of those reports.

## 2. Create the settings

```powershell
cd <your project>
autopilot init                        # base branch: main, else master, else the current branch
autopilot init --base-branch develop  # or name it
```

If the repository already has `.autopilot/autopilot.json` (committed after `init`), `autopilot project add <key> --repo <repo>`
seeds the workspace settings from it instead of detecting commands, and says so. The workspace copy is the one the pool
uses: after you edit the repository file, `autopilot project import-local <repo> --key <key>` copies it over again, and
`autopilot doctor --project <key>` warns while the two differ.

`init` prints the base branch it chose and how to change it (`autopilot init --force
--base-branch <name>`, or edit `baseBranch`).

Two more settings in `autopilot.json` decide how fresh the base is:

- `remote` (default `"origin"`): the git remote the base branch is compared with, and that
  doctor, the pipeline's base warning and the Azure DevOps publisher name. Set it when your
  remote has another name, for example `"remote": "upstream"`. The Azure DevOps module's own
  `remote` wins over it; without one, the module uses this value.
- `fetchBeforeRun` (default `true`): before triage, implement and a pool run, Autopilot runs
  `git fetch <remote> <baseBranch>`, so the base is not as old as your last manual fetch. A
  failed fetch (no network, no access) is a warning in the run log, or a "FetchWarning" event on
  the Pool page, and the run goes on with the refs it has. Set it to `false` to never fetch.

This writes:

| File | What it is |
|---|---|
| `.autopilot/autopilot.json` | All settings, with defaults for your project |
| `.autopilot/README.md` | What every setting means |
| `.autopilot/tasks/001-example.md` | An example task (marked done, so it is not picked up) |
| `.gitignore` line | `.autopilot/out/` stays out of git |

Commit `.autopilot/` so the settings are reviewed like code.

### A repository without a solution yet

A new repository has no project file, so no build or test command can pass on its base branch. Add it with the setup
task instead of writing commands by hand. Both ways do the same (one shared code path, `SetupWarning`):

- **Web UI:** in the *Add a project* wizard choose to add the project without a passing build and test.
- **Command line:** `autopilot project add <key> --repo <path> --source local --base-branch main --yes --without-build`.

Either way Autopilot saves placeholder build and test commands that fail loudly, uses the default `writablePaths` when
none are given, files the local task "Set up build and test" and records it as the setup warning of the project. The pool
starts no other task of the project until that task is closed or the warning is turned off on the Pool page. While it is
open, `autopilot doctor --project <key>` prints one line, "waiting for the setup task #N", instead of failing the
writable paths, build and test checks; they run as before once the task is closed. Running the command again does not
file a second task. A repository without a git remote keeps the default publisher `local` (`modules.publisher.type`):
the finished draft stays in the workspace and nothing leaves the machine.

## 3. Check the settings

Open `.autopilot/autopilot.json` and check at least:

- `commands.build` and `commands.test`.
- `writablePaths`: where the agent may write. Keep it to source and test folders.
  `init` writes `src/**` and `tests/**` when those folders exist, else one entry per
  folder that holds a `*.csproj` (for example `Shop.Api/**`), else an empty list. It never
  writes `**`. An empty list fails `autopilot doctor` until you fill it in.
- `context`: your project's rules for agents (see the next section).
- `riskPaths`: files the agent may never change and that always go to a person,
  for example auth code, settings files, project and package files. The defaults
  cover common .NET files; add your own. A pattern starting with `!` takes matches back (the last matching
  pattern wins; see ADR 0142): the auth default skips `Author*` files.
- `gate`: limits on files and lines per change.
- `publisher.draft` (default `true`): pull requests are opened as drafts. `false` opens normal ones.
  Autopilot never votes, marks ready, sets auto-complete or merges, whatever the value.
- `modules.publisher.type` (default `local`): where a finished task goes. `local` keeps the draft in `.autopilot/`;
  `azure-devops` pushes the branch and opens a pull request through the Azure DevOps API; `github` pushes the branch to the
  project's remote and opens one pull request per task with the `gh` CLI you are signed in with
  ([docs/GITHUB-PUBLISHER.md](GITHUB-PUBLISHER.md)). The Settings card "Where drafts go" offers all three. Switch it on purpose: it decides whether code leaves the machine.
- `commitStyle`: how the agent words its commits and the draft pull request title.
  `"conventional"` (the default) writes `type(scope): subject`, so a commit-msg hook that
  asks for [Conventional Commits](https://www.conventionalcommits.org/) accepts it. The
  type comes from the task labels (`bug` is `fix`, `docs`, `test`, `refactor`, `perf`,
  `ci`, `build`, `chore`/`maintenance`; anything else is `feat`), an optional scope from a
  `scope:xyz` label, and the subject is the task title in lower case, cut at a word so the
  first line is at most 72 characters. The task id goes in a `Refs: #<id>` footer. No
  agent or co-author trailer is ever added. `"id-conventional"` puts the task id first
  instead, `#784 fix(gate): subject` for commits and pull request titles, with no footer; the
  whole first line still fits in 72 characters. Pick it only when your commit-msg hook accepts
  a `#<id> ` before the type: the usual Conventional Commits hooks reject it. `"plain"` keeps
  the old `<id>: <title>`.
- `stripAgentTrailers`: `true` removes `Co-Authored-By:` and "Generated with ..." lines from the
  commits the pool makes. Default `false`: messages stay as they are. Commits already made are
  not rewritten.
- `adr.path`: the folder of your architecture decision records (markdown files named
  `NNNN-title.md`), default `docs/adr`. The Decisions group of the Knowledge page lists, edits, supersedes and deletes them
  there; it only touches files in this folder and never commits.
- `roles.*.model`: the Claude model per role, for example `"sonnet"`. Empty means
  Claude Code's default.

## 4. Give the agents your project rules

If your team has rules a newcomer must read (layering, naming, "no new packages",
architecture decisions), list them in `context`:

```json
"context": ["docs/agent-rules.md", "docs/decisions/"]
```

- Each entry is a file or a folder, relative to the project root. A folder includes every
  file in it. No wildcards, no absolute paths, no `..`.
- The text is read from the **base commit**, not from your working tree, so only
  committed rules count. `autopilot doctor` fails when a path is not in the base commit
  and says to commit it.
- It is added to the triage, implementer and reviewer prompts under the heading
  "Project rules and context", at most 40 KB (40,960 characters) in total. Past that the
  text is cut, with a note naming what was left out. Binary files are skipped.
- The paths are protected: the hook denies every write to them and the gate rejects a
  change that touches them (`paths.protected`), so the agent cannot rewrite its own rules.

Triage also gets the list of `riskPaths` and protected paths, with the rule that a task
which can only be done by changing one of them goes to a person (`needs-human`, naming
the path).

## 5. Choose where tasks come from

- **Local (default):** one markdown file per task in `.autopilot/tasks/`, named
  `<id>-<slug>.md`, starting with `# Title`. Optional lines `Labels: a, b` and
  `Status: done`.
- **Azure DevOps:** see [AZURE-DEVOPS.md](AZURE-DEVOPS.md). Set `"recordTriage": "local"`
  in its settings to keep triage results only in `.autopilot/out/triage/` and write
  nothing to Azure DevOps.

With a remote source, task files in `.autopilot/tasks/` are not read; `autopilot doctor`
warns when open ones exist. To work on them for one run, add `--source local` to
`triage`, `implement` or `run`. Drafts of such a run stay local bundles.

Write tasks the way you would for a new colleague: what is wrong or wanted, and how
you will know it is done. Vague tasks are sent back to a person by triage, which is
the point.

## 6. Choose where drafts go

- **Local (default):** a bundle in `.autopilot/out/runs/<id>/`.
- **Azure DevOps:** the bundle, then a draft pull request opened by the agent's own
  identity. Set up that identity with the least rights and a branch policy that needs
  a human reviewer. See [AZURE-DEVOPS.md](AZURE-DEVOPS.md).

## 7. Optional: diagnostics

If your application writes JSON Lines logs, point the read-only diagnostics MCP server
at them so triage and the implementer can look up errors:

```json
"diagnostics": { "type": "jsonl", "settings": { "path": "logs/app.jsonl" } }
```

The path must be inside the project.

## 8. Secrets

Secrets are read only from user environment variables starting with `AUTOPILOT_`,
for example `AUTOPILOT_ADO_PAT`. They are never written to files. The agent and the
build and test runs get a clean environment that does not contain them.

## 9. Run doctor, then start small

```powershell
autopilot doctor
autopilot triage
autopilot implement <one small task>
```

By default `doctor` runs the build and test commands on a clean temporary checkout of the
base commit, the way the gate does, so a passing doctor means the gate can build. Use
`--in-place` to run them in the project folder instead, or `--skip-build` to skip them.
When one fails, doctor prints up to 20 relevant lines (error lines first) and saves the
full output to `.autopilot/out/doctor/build.log` or `test.log`.

The configured `commands.build` and `commands.test` lines are always allowed for the
implementer exactly as written, even with quotes or options such as `-p:Name=Value`
that the hook otherwise denies; extra trailing arguments must pass the normal rules.

Read the draft and the gate report before you trust the next one.

## 10. Add your own evals

Put cases in `.autopilot/evals/` (format in [EVALS.md](EVALS.md)) to measure how the
agent does on your kind of work before and after you change prompts, models or limits.

## A project that was added before the analysis existed

The add-project wizard reads the git history, can run the onboarding analysis and looks for the repository's agent
files. A project registered before that (for example one moved over from an older registry) never had these steps, so
its page shows **Finish setting up this project** until each item is done or skipped.

**What happens by itself (free).** While Conventions or Repository assets is open, the page reads the git history and
lists the agent files. No agent runs and nothing is written. A row then shows what was found, for example
`Detected: {type}: {subject}` with `41 of 50 commits look like feat(scope): …`. **Use it** on the Conventions row
writes the detected templates to the project settings; a template that was not detected keeps its default. Pull request
titles are not in the git history, so that template stays as it is.

**Set up from the repository…** opens one dialog. Nothing is written until you press **Set up**; Cancel and Esc write
nothing. Untick what you do not want.

1. **Conventions** (free): writes the detected branch, commit and pull request templates to the project settings.
2. **Style rule** (costs an agent run): the onboarding analysis, at most 30 steps and 200,000 tokens. It is ticked by
   default, so untick it if you do not want to pay for it. The result is only a **Code style proposal** to review on the
   Knowledge page; nothing goes into the repository or `docs/knowledge` before you accept it. The step is not shown when
   the analysis is not available in your version of Autopilot or is already running.
3. **Repository assets** (your choice): keep them off, rules only, or rules and skills. "Rules only" is recommended
   when the repository has rules or instruction files. MCP config and settings files are never used.

The repository's agent files always need a person's choice: they are instructions the agent may follow (prompt
injection), so the detection never turns them on. Only your **Set up** (or the Settings page) changes `repoAssets`.
Choosing **Keep them off** counts as reviewed.

## Limits to know

The hook controls the agent's tools, but code the agent writes runs during build and
test with your user's rights. Run the tool on a machine or OS user that has no access
to secrets you care about. A stronger sandbox is on the [roadmap](ROADMAP.md).
