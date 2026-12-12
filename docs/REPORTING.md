# Reporting

How to report a bug or an idea. The short version is in the [README](../README.md#for-agents-using-this-repository).

## Reporting a problem or an idea

Report in [ihor-poliukhovych/autopilot](https://github.com/ihor-poliukhovych/autopilot/issues)
with one of the issue templates in `.github/ISSUE_TEMPLATE`:

- `bug_report.yml` (**Bug report**): something does not work as documented. Fields: what
  happened, steps to reproduce, version and OS, logs.
- `feature_request.yml` (**Feature request**): something is missing. Fields: the problem,
  the proposed solution, alternatives considered.

Put this into a bug report:

- **Version**: `autopilot --version`, or `version` in `GET http://localhost:<port>/api/state`
  of the running UI; plus the OS.
- **The command** you ran, exactly (or the UI page and the button).
- **The output**: what it printed, and `autopilot doctor --project <key>` for setup problems.
- **The log path**: the run folder, `POOL-REPORT.md`, the job log or `ui.log` from
  [step 9 of the guide](CLI.md#using-autopilot-step-by-step), with the relevant lines pasted.

Remove secrets, tokens and private paths first.

With the GitHub CLI:

```powershell
# a bug, with the bug template (gh asks for the title and the body)
gh issue create --repo ihor-poliukhovych/autopilot --template "Bug report"

# a bug in one line, without prompts
gh issue create --repo ihor-poliukhovych/autopilot --label bug --title "pool run stops after the first task" --body-file bug.md

# an idea, with the feature template
gh issue create --repo ihor-poliukhovych/autopilot --template "Feature request"

# or open the issue form in the browser
gh issue create --repo ihor-poliukhovych/autopilot --web
```

**The Feedback button** in the UI header does the same without the CLI. Pick Bug, Idea or
Question, write a title and a description, and keep "Include the version, the operating
system and this page" ticked if you want. The server first removes secrets, tokens, local
paths and your user and computer names, and shows you the exact text. *Open GitHub* then
opens a prefilled new issue on GitHub in your browser (bug template for bugs, feature
template for ideas and questions); nothing is sent until you submit it there. The *Error
report* type redacts pasted error details the same way and hands them on only after you
press *Confirm*.
