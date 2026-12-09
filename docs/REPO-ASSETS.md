# Repository assets (`repoAssets`)

A repository can carry its own agent assets: `CLAUDE.md` rules, skills, MCP config and Claude Code settings.
The project setting `repoAssets` in `.autopilot/autopilot.json` decides which of them an agent run may see.

```json
{ "repoAssets": "none" }
```

## What an agent run sees

| Value | Rules (`CLAUDE.md` and similar) | Skills | MCP config | Settings files |
|---|---|---|---|---|
| `none` (default) | no | no | never | never |
| `rules` | yes | no | never | never |
| `rules+skills` | yes | yes | never | never |

- **`none`** is the default of the setting. When a project is added, the auto setup (ADR 0105) turns it to
  `rules` if the repository has rule files tracked by git, none looks like it holds a secret (a token, key, connection string, or a key=value with a secret-shaped value; prose such as "Secrets: never commit them" does not count, ADR 0134) and together they
  are at most 128 KB; it says so on the project checklist, where Undo puts `none` back. Skills stay off.
  With `none`, nothing from the repository is used. The run is isolated
  from the repository's Claude Code setting sources and only gets Autopilot's own prompt and the project
  context files listed in `context`.
- **`rules`** lets the run read the repository's rules files.
- **`rules+skills`** lets the run read the rules and use the repository's skills.

Any other value is rejected by the config check with the message `repoAssets is "...". Use one of: none, rules, rules+skills.`

## Choosing files one by one (`repoAssetFiles`)

```json
{ "repoAssets": "none", "repoAssetFiles": [".claude/rules/code-style.md"] }
```

`repoAssetFiles` lists repository-relative paths of single files the agent may see. It is empty by default, so nothing is
selected until a person selects it, and no project rule reaches the agent before that. A listed file is given whatever
`repoAssets` says, so you can take the code rules without a `CLAUDE.md` written for interactive work. Only files the detector
finds as rules or skills count; MCP config, settings files and any other path are ignored. Paths with `..`, a drive or a leading
slash are rejected by the config check, and at most 100 files can be listed (ADR 0128).

The detector finds `CLAUDE.md`, `AGENTS.md`, `.claude/rules/**` and the other rule files, and skips `.claude/worktrees/` and nested
checkouts (a folder with a `.git` file). `autopilot project add` and the web pages list each file with its size and source.

For unattended runs `autopilot doctor` warns when a file the agent will get (by group or by selection) contains a phrase such as
"wait for approval" or "ask the user": nobody answers in an unattended run. It is a warning, not a block.

Not done yet: applying a rule with `paths:` front matter only to tasks that touch those paths.

## MCP config and settings files are never applied

Whatever the value, MCP config and settings files are **never applied automatically**. They can run commands,
so a person must never be surprised by them. In Core, `RepoAssets.AllowedSources(value)` lists the sources
allowed for each value; it never contains `mcp` or `settings`, and a test keeps it that way.

## Prompt injection warning

Rules and skills are instructions from the repository. A file written by someone else, or changed in a pull
request, can try to steer the agent. The UI and the CLI show `RepoAssets.PromptInjectionWarning` wherever a
person can turn the setting on. Turn it on only for repositories you trust, and review changes to these files
like code.

## Related projects are another kind of outside folder

`repoAssets` is about the project's own repository. A different setting, `related`, lets triage and the implementer read the
repositories of other projects of the workspace, read-only at their base branch:

```json
{ "related": [ { "project": "backend", "why": "the API contracts the client calls" } ] }
```

Their rules files are not applied to the run: the prompt only names the folder and tells the agent to read its `AGENTS.md` or
`CLAUDE.md` first, as it would read any file. The folders are read-only folders of the tool policy (Read, Grep and Glob; Write,
Edit and Bash are denied). The same prompt-injection warning applies: a related repository is text written by someone else.
Details are in [POOL.md](POOL.md#related-projects-adr-0099).

## Status

This part adds the setting, its check, this document and the warning text. The runner does not read the
setting yet: it keeps isolating the repository's setting sources for every value. Making the runner follow the
table above is a follow-up item.
