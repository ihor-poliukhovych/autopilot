# Azure DevOps MCP server (`autopilot ado mcp`)

`autopilot ado mcp` starts an MCP server over stdio that gives a Claude Code session, or an agent, read
access to the project's Azure DevOps work items, pull requests, branches, repository and project. It is
the same connector the `ado` commands use (see [AZURE-DEVOPS.md](AZURE-DEVOPS.md)), offered as tools.

- **Settings:** the project's existing Azure DevOps settings (`modules.workItems` or
  `modules.publisher` with `"type": "azure-devops"`): `organizationUrl`, `project` and `repository`.
  Nothing new to configure. Without `repository`, the work item and project tools still work and the
  repository tools answer with an error.
- **Sign-in:** always your own `az login` (the Azure CLI token for Azure DevOps), whatever `auth` the
  project uses for the pool. Run `az login` once before you start a session.
- **Output:** stdout carries only the MCP protocol. Every message for a person (a bad setting, a project
  that does not use Azure DevOps) goes to stderr, and the command exits with code 1.

## Tools

All tools only read. Each one has a typed input schema; a call whose arguments do not fit it (for example
`pull_request_show` without `id`) gets an MCP error result, and the server keeps running. Answers are one
JSON object each; lists are capped at 200 items and long text is cut.

| Tool | Input | What it returns |
| --- | --- | --- |
| `work_item_show` | `id` (integer, required) | One work item: id, revision and its fields. |
| `work_item_query` | `wiql` (string, required), `top` (integer, 1-200, default 50) | The matching work items: id, type, state, title, assignee, tags. |
| `pull_request_list` | `status` (`active`, `abandoned`, `completed`, `all`; default `active`), `top` | Pull requests of the repository. |
| `pull_request_show` | `id` (integer, required) | One pull request: title, description, state, draft flag, branches, link. |
| `pull_request_threads` | `id` (integer, required) | The comment threads of a pull request with their comments. |
| `branch_list` | `pattern` (name prefix, optional) | Branches with their head commit. |
| `branch_compare` | `baseBranch`, `target` (strings, required) | Commits ahead and behind, and the common commit. |
| `repository_info` | none | Repository id, name, default branch, web and clone links. |
| `project_info` | none | Project id and name. |

A call to any other tool name is refused.

## Write tools: not yet

The server registers **no** write tool: no work item create, update, state change or comment, no pull
request create, retarget or abandon, no branch create or delete. Write tools come in a follow-up. They
will be off by default, turned on per project, and every write will be recorded in the shared write-tool
audit (one audit for all connectors). Until then, use the `ado` commands (`autopilot ado pr ...`,
`autopilot ado branch ...`), which only write with `--yes`.

## Register it in Claude Code

With the Claude Code CLI, for one project (`--project` takes a path or a workspace project key):

```powershell
claude mcp add autopilot-ado -- autopilot ado mcp --project D:\src\shop
```

For a project in a workspace:

```powershell
claude mcp add autopilot-ado -- autopilot ado mcp --project shop --workspace D:\autopilot
```

Or put it in the repository's `.mcp.json`, so everyone who opens the folder in Claude Code gets it:

```json
{
  "mcpServers": {
    "autopilot-ado": {
      "command": "autopilot",
      "args": ["ado", "mcp", "--project", "."]
    }
  }
}
```

Claude Code shows the tools as `mcp__autopilot-ado__work_item_show` and so on. To let a session call them
without asking, allow `mcp__autopilot-ado` in the session's permissions; they all only read.

Check it with `claude mcp list`. If the server does not start, run `autopilot ado mcp --project <path>`
in a terminal: the reason is printed on stderr (for example "This project does not use Azure DevOps").
A sign-in problem shows up as an error result of the first tool call; run `az login` and try again.
