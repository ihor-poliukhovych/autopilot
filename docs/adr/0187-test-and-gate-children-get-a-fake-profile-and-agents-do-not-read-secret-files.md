# 0187. Test and gate children get a fake profile, and agents do not read secret files

## Status

accepted

## Date

2026-12-15

## Context

Code that an agent wrote runs when the project's build and test commands run, in the agent's own runs and in the merge
gate. Those children started from an allow-list of environment variables
([ChildEnvironment](../../src/Autopilot.Core/Process/ChildEnvironment.cs)) that still held `USERPROFILE`, `HOME`, `APPDATA`
and `LOCALAPPDATA`. Test code could follow them to the person's stored sign-ins: CLI token files, git credential helpers,
NuGet feed passwords. Separately, the PreToolUse hook blocked writes to `.env` and `appsettings.*.json`, but Read and Grep
could open them.

A separate operating-system user ([ADR 0109](0109-agents-and-gate-commands-run-as-a-separate-local-windows-user.md), proposed)
or a container is the real boundary, but it needs a decision and tests on a real second account, which has not happened.
Claude Code itself must keep the real profile: its sign-in lives there.

## Decision

1. Build, test and gate children get a per-run fake profile folder. `ShellRunner` and `ProcessRunner` (with
   `isolateProfile`) point `USERPROFILE`, `HOME`, `APPDATA` and `LOCALAPPDATA` into a new folder under the system temp folder
   and remove `HOMEDRIVE`, `HOMEPATH` and the `XDG_*_HOME` variables. `NUGET_PACKAGES` (the real package cache) and
   `DOTNET_CLI_HOME` (the real profile) are set first, unless the environment already names them, so a restore still finds
   its packages. The folder is deleted when the child ends.
   `RunAsProcessLauncher` already drops the person's profile variables and runs as another account with its own loaded
   profile; a folder in the person's temp folder would not be writable for that account, so it gets no fake folder.
2. Claude Code ([ClaudeEnvironment](../../src/Autopilot.ClaudeCode/ClaudeEnvironment.cs)) and the sign-in run
   ([ClaudeAuth](../../src/Autopilot.ClaudeCode/ClaudeAuth.cs)) keep the real profile. So do the commands that must sign in
   as the person: the setup command, a configured sync command and a missed scheduled run.
3. The PreToolUse hook denies Read and Grep of secret files in the worktree: `.env`, `.env.*` (but not `.env.example`,
   `.sample`, `.template`, `.dist`, `.defaults`) and `appsettings.*.json` (but not `appsettings.json`). A Grep `glob` that
   names such files is denied too. The reason names the file and the setting. A project allows files with
   `secretFilesReadable` in `.autopilot/autopilot.json`: globs relative to the project root.
4. `autopilot doctor` warns when `sandbox.runAs` is not set, because the sandbox is then off: build and test run as the person,
   with only the fake profile folder between the code and the person's sign-ins.

## Consequences

Good: test code started by Autopilot no longer finds stored CLI tokens, git credentials or private NuGet feed logins by
following the usual profile variables. The agent keeps its sign-in. An agent cannot read `.env` or `appsettings.Production.json`
with the file tools by mistake. The change adds no setting that has to be set, and the old behaviour is a parameter away.

Bad: this is not an operating-system boundary. Code that computes the person's real home folder another way (the account
database, a hard-coded path, `TEMP` which still points into the real profile) can still read it, and nothing here closes
the network. A private NuGet or npm feed that is signed in through the person's profile file fails in a build or test
command until its token is passed with `passEnvironment`. A Grep over a folder can still show a matching line of a committed
`appsettings.Development.json`, because the hook sees the folder, not the files; a search of the file itself is denied.
Bash is not changed: its short command list already keeps the agent from `cat`.

## Alternatives considered

- Remove the profile variables instead of replacing them: many tools fail when `HOME` or `APPDATA` is unset and write to a
  default folder in the current directory.
- A fake profile for Claude Code too: the agent would lose its sign-in and its settings.
- A separate OS user or a container now: left to ADR 0109, which still waits for its owner's answers and real tests.
- Deny every file named like a secret in a Grep over a folder: it would block most searches of the project root. A folder search
  is left open and the gap is named above.
