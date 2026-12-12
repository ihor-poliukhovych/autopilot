# MCP servers

The read-only MCP servers of Autopilot.

## The MCP server

`autopilot mcp diagnostics --project <key>` is a read-only
[MCP](https://modelcontextprotocol.io) server over stdio
(`src/Autopilot.Cli/Commands/McpCommand.cs`; tool names in
`src/Autopilot.Core/Diagnostics/DiagnosticsMcp.cs`, the server in
`src/Autopilot.Diagnostics`). It serves the project's application log (a JSON Lines file
set in `modules.diagnostics`: `"type": "jsonl"` with `settings.path`). The pipeline starts it
for the triage and implementer agents itself; you can also add it to your own Claude Code
session to look at the same log. Nothing it offers can change the application.

Add it to Claude Code:

```powershell
claude mcp add diagnostics -- autopilot mcp diagnostics --project shop
```

Or in the project's `.mcp.json`:

```json
{
  "mcpServers": {
    "diagnostics": {
      "command": "autopilot",
      "args": ["mcp", "diagnostics", "--project", "shop"]
    }
  }
}
```

Its tools (Claude Code names them `mcp__diagnostics__<tool>`):

| Tool | What it does |
|---|---|
| `list_recent_errors` | Recent errors grouped by exception type and route, most frequent first, with counts, first and last seen and a sample message; a good first call. |
| `get_error_details` | Up to 3 full samples (message, route, status code, duration, stack trace) of one error group, by exception type and optionally route. |
| `search_logs` | Log events whose message or exception contains a text, newest first, optionally only one level. |
| `get_endpoint_stats` | Per route: request count, failed requests, error rate and p50/p95 duration, busiest first. |

### Azure DevOps MCP server

`autopilot ado mcp --project <key or path>` is a second read-only MCP server over stdio
(`src/Autopilot.Cli/Commands/AzureDevOpsMcpCommand.cs`) for projects that use Azure DevOps. It
reads work items, pull requests and branches with your own `az login`; full guide in
[AZURE-DEVOPS-MCP.md](AZURE-DEVOPS-MCP.md).

```powershell
claude mcp add autopilot-ado -- autopilot ado mcp --project shop
```

Its tools (`mcp__autopilot-ado__<tool>`):

| Tool | What it does |
|---|---|
| `work_item_show` | One work item: id, revision and its fields. |
| `work_item_query` | Work items matching a WIQL query: id, type, state, title, assignee, tags. |
| `pull_request_list` | Pull requests of the repository, by status. |
| `pull_request_show` | One pull request: title, description, state, draft flag, branches, link. |
| `pull_request_threads` | The comment threads of a pull request with their comments. |
| `branch_list` | Branches with their head commit, optionally by name prefix. |
| `branch_compare` | Commits ahead and behind between two branches, and the common commit. |
| `repository_info` | Repository id, name, default branch, web and clone links. |
| `project_info` | Project id and name. |
