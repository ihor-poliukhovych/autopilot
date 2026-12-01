# CLI

## Pushing tasks from another system

A team that keeps its own task system can push task changes into Autopilot with the CLI. Each task carries the
id it has in the other system, `<system>:<id>`, so a repeated push updates the same task and never creates a
duplicate. This is the inbound half only: Autopilot calls no external service.

The external id is `<system>:<id>`. The system is a lowercase slug matching `[a-z0-9][a-z0-9-]*` (for example
`jira`, `acme-crm`); the id is any non-empty text. A malformed value is rejected with a non-zero exit code and
nothing is created. The external id is shown by `task show`.

### Create or update

```
autopilot task upsert --external jira:ABC-12 --title "Fix the login redirect" \
    --body-file body.md --label bug --label auth --state open --project demo
```

- No task has the id: it is created and its number is printed (`Created task 5: ...`).
- A task has the id: its title, body, labels and state are updated (`Updated task 5: ...`).
- Nothing differs: `Unchanged task 5: ...`, no new history entry. Running the same call twice is safe.
- `--state open|closed` closes or reopens the task; any other value is an error. Left out, the state stays.
- `--body-file <file|->` reads the body from a file or standard input; a missing file is an error. Left out, the body stays.
- `--label` repeats or takes commas. Left out, the labels stay.

### A whole task from JSON

`--from-json <file|->` reads the task from a file, or from standard input with `-`:

```
autopilot task upsert --from-json task.json --project demo
cat task.json | autopilot task upsert --from-json - --project demo
```

```json
{
  "external": "jira:ABC-12",
  "title": "Fix the login redirect",
  "body": "Steps to reproduce ...",
  "labels": ["bug", "auth"],
  "state": "open"
}
```

`external` and `title` are required; `body`, `labels` and `state` are optional. Invalid JSON, a missing
required field or a field of the wrong type is an error with a non-zero exit code, and nothing is created.
An option given on the command line wins over the same field in the file. Standard input can serve only one
of `--from-json -` and `--body-file -`.

### Find and read

```
autopilot task find --external jira:ABC-12 --project demo      # prints: 5 open
autopilot task show 5 --json --project demo
autopilot task list --json --project demo
```

`find` prints the task number and state, and exits non-zero with a message when no task matches. `--json` on
`task show` (under `task`), `task list` and `task find` prints, per task: `number`, `externalIds`, `state`,
`labels`, `poolState`, `branch` and `pullRequest` (null when absent).
