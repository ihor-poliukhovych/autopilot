# Agent instructions

**If you are using Autopilot (you were given this repository or its link to run it, add tasks, read
results): read [README.md](README.md#for-agents-using-this-repository) first.** Use the `autopilot` CLI and
the MCP tools; do not edit Autopilot's source to get something done; report what is missing or broken as a
GitHub issue (the README section "Reporting a problem or an idea" has the exact commands).

**If you are working on a task in this repository** (a task from the pool, a pull request, a contribution),
the "use, don't edit" rule above does not apply to you: change the code as the task says, within its
`Paths:`, and follow [CONTRIBUTING.md](CONTRIBUTING.md) and [docs/RULES.md](docs/RULES.md).
For a UI change, follow [docs/knowledge/ui/actions.md](docs/knowledge/ui/actions.md).

**Numbering a record.** Before you add an ADR or a `D-` entry, run `autopilot adr next --project <key>` (add `--kind decision` for a `D-` entry) and use the number it prints; do not guess "the next free number", parallel sessions take the same one. Each call hands out a number once.
