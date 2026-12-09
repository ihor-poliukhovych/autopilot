# Sandbox options for agent runs on Windows

Status: proposal. The decision record is [ADR 0109](../adr/0109-agents-and-gate-commands-run-as-a-separate-local-windows-user.md), still `proposed`.
Update: the merge gate now starts its build and test commands through a process launcher, and the setting `sandbox.runAs` makes it run them as a separate Windows account (an opt-in seam, off by default; see [GATE.md](../GATE.md#run-the-build-and-test-as-another-windows-account)). Agents themselves are not covered yet, and the decision stays open.
Roadmap item: [Agents as a separate operating-system user](../ROADMAP.md#agents-as-a-separate-operating-system-user).

## The problem

Autopilot starts Claude Code (`claude -p`) for every agent run and starts the project's build and test commands
for the agents and for the merge gate. All of them run as the person who started Autopilot. What stops them today:

- The PreToolUse hook (`src/Autopilot.ClaudeCode/Hooks/PreToolUseHook.cs`) checks the agent's tool calls against the
  run's policy. It controls the agent's tools, not the code the agent writes (DESIGN.md, "Limits of the sandbox").
- Build and test commands and `claude` start from an empty environment plus an allow-list
  (`src/Autopilot.Core/Process/ChildEnvironment.cs`); `ANTHROPIC_*` and `AUTOPILOT_*` are never passed. This hides
  environment variables only, not files.
- The threat model in [UI.md](../UI.md) says the agent can open the UI port like any local program, and that the
  Claude Code sandbox does not run on native Windows, so on Windows only the hook applies.

The code the agent writes runs during build and test with the person's rights. This document compares five ways to
put a boundary around that.

## How the table was filled

No option was tried on a machine for this document. A cell is either a fact the repository's code or docs state
(the source is named), a fact about the platform that comes from the vendor's documentation as the author knows it
and is **not verified here**, or "not tried" with the reason. Treat every "not verified" as a question to check
before the decision is accepted.

## The five options

1. **Separate local Windows user.** A standard (non-administrator) account, for example `autopilot-agent`. Autopilot starts
   `claude`, the hook and the build and test commands as that account.
2. **WSL2 with bubblewrap.** The agent and the commands run inside a WSL2 Linux distribution, where Claude Code's own
   sandbox (bubblewrap on Linux) can be turned on.
3. **Docker Desktop.** One container per run, the worktree mounted in.
4. **Windows Sandbox.** The disposable Windows desktop that ships with some Windows editions.
5. **Claude Code's sandbox on native Windows.** The sandbox setting of Claude Code, run without WSL2.

## Comparison

| Question | 1. Separate local Windows user | 2. WSL2 with bubblewrap | 3. Docker Desktop | 4. Windows Sandbox | 5. Claude Code sandbox on native Windows |
|---|---|---|---|---|---|
| Setup and admin rights | Creating the account and setting folder permissions needs an administrator once. After that no admin rights are needed per run. Starting a process as another user needs that user's credential stored or a scheduled task or service for it: not tried, so the exact mechanism is open (question 2). | Installing WSL2 and a distribution needs an administrator once (vendor docs, not verified here). Bubblewrap and Claude Code are installed inside the distribution. Not tried. | Installing Docker Desktop needs an administrator and a WSL2 or Hyper-V backend; the licence terms for a company are the user's to check (vendor docs, not verified here). Not tried. | A Windows Pro, Enterprise or Education edition and the optional feature switched on, which needs an administrator once (vendor docs, not verified here). Not tried. | No setup: it is a Claude Code setting. UI.md states it does not run on native Windows, so there is nothing to set up. |
| `claude -p` login | The agent user has its own Claude Code config folder, so its sign-in is a second one made once as that user (`claude auth login`). The code already reads the config folder from the process (`ClaudeAuth.Setup`, `CLAUDE_CONFIG_DIR`). It can be the same subscription account or another. Not tried. | A separate sign-in inside the distribution, in the Linux user's config folder. Not tried. | Each container needs the sign-in: a mounted credential folder or a login inside the image. Mounting the person's folder gives the container the person's credential. Not tried. | The sandbox starts clean each time, so the sign-in has to be put in each time or a folder mapped in. Not tried. | The person's own sign-in, unchanged (the agent runs as the person). |
| Access to worktree, workspace and hook | The agent user needs read and write on the run's worktree and run folder, and read on the hook program and the policy file. The person's workspace (`.autopilot`, with the database and settings) is not reachable by default, which is a gain, but the hook log and counters live in the run folder, so that folder must be writable by the agent user. The `autopilot` executable must be readable and runnable by the agent user: today it sits in the person's profile, so a shared install folder is needed (question 3). Not tried. | Worktrees on the Windows disk are reached through `/mnt/c`, which is slow and has different file permissions; worktrees inside the distribution are fast but are another place Autopilot does not look today. The hook would need a Linux build of `autopilot`. Not tried. | Worktree mounted into the container; the hook needs a Linux build of `autopilot` in the image. Paths inside and outside differ, and Autopilot's policy paths are Windows paths. Not tried. | A mapped folder can be read-write or read-only. The sandbox is torn down when closed, so the hook log must be in a mapped writable folder. Not tried. | Same as today: everything the person can reach. |
| Gate build and test | The gate's clean checkouts and its build and test commands would run as the agent user, so the code under test cannot read the person's files. The toolchain (SDK, NuGet cache, Node) must be installed for or reachable by that user; the NuGet cache and the like go in that user's profile. Not tried. | Needs the SDK inside the distribution, and tests that pass on Windows may differ on Linux (paths, line endings, case). Not tried. | Needs an image with the SDK and a cache volume; cold builds are slower. Tests that need Windows would not run in a Linux container. Not tried. | Needs the SDK installed on every start, or a mapped folder with it; cold start on every run. Not tried. | Same as today. |
| Network limits and the UI port | Windows Firewall rules can be written per user, so the agent user could be denied the UI's loopback port (`New-NetFirewallRule` with a local user condition; not tried, and whether the rule applies to loopback traffic is not verified). The Claude API host and any package hosts must stay allowed. | Claude Code's sandbox can restrict network to allowed hosts (upstream docs, not verified here). WSL2 reaches Windows services on the host by address, so the UI port may still be reachable depending on the WSL networking mode (not verified). | A container can run with no network or with its own; the host's loopback port is reachable only when the container is given a route to it. The Claude API host must stay allowed. Not tried. | Networking can be turned off in the sandbox's configuration; then `claude -p` cannot reach the API either (vendor docs, not verified here). Not tried. | None on native Windows. The UI port is open to the agent (UI.md). |
| What a hostile agent still reaches | Its own sign-in; files and environment variables that are readable by every user (see the next section); allowed network hosts; loopback services other than the denied UI port; the hook log in its run folder. Not the person's profile, workspace, credentials or secrets, as long as permissions are set so. | Everything it can read inside the distribution, including its sign-in. WSL2 exposes the Windows drives under `/mnt` by default, so the person's files are readable unless automount is turned off (not verified here). A kernel or bubblewrap flaw would cross the boundary. Not tried. | The mounted folders and the sign-in given to it; the host through any mounted socket or loopback route. Docker Desktop's own attack surface is a separate concern. Not tried. | The mapped folders, the sign-in put in, the network if on. It is a disposable machine, so a persistent foothold is gone at the end. Not tried. | Everything the person can reach. Only the hook limits the tools. |
| Upkeep | One extra account: password or credential rotation, permissions on new folders (each new project folder and tool location), a second sign-in that can expire, toolchain updates for that user. Not tried, so the real weight is unknown. | A second operating environment to patch (distribution, bubblewrap, Claude Code, SDK) and a Linux build of Autopilot's hook to ship. | Image builds and updates, Docker Desktop updates and licence, volume cleaning. A Linux build of the hook. | Per-run startup script, installing tools every time or keeping a mapped cache. Edition limit. Windows Sandbox runs one instance at a time (vendor docs, not verified here), which clashes with a pool of agents. | None. |

## Recommendation

Run the agents and the gate's build and test commands as **a separate local Windows user** (option 1).

Why this one:

- It is the only option that works on the platform Autopilot is mostly tested on (README: day-to-day testing is on
  Windows) without a second operating system, a Linux build of the hook, or a different path layout.
- It is the boundary UI.md and the roadmap already name as "the real fix".
- It answers the largest exposure today: code the agent wrote, running with the person's whole profile. Windows
  file permissions, not a prompt or a hook, keep the person's files and workspace out of reach.
- The pool runs several agents in parallel; options 3 and 4 add start-up cost per run, and option 4 is one instance at a time (not verified).

What it does not do is stop the agent from using the network, so it is the first layer and not the last. A
firewall rule per user and, later, WSL2 or a container for the gate's tests can be added on top of it. Option 5 is
not available on native Windows, and options 2 and 3 are worth a second look only if the first one proves too heavy
to keep running.

## What is still exposed after option 1 is in place

These stay reachable by a hostile agent. Each is a known limit, not a defect of the option.

1. **The agent's own Claude credential.** The agent user signs in to Claude Code, so its token sits in that user's
   profile and the agent can read it. A stolen token is a subscription account that can be used from elsewhere.
   Mitigation: sign the agent user in with an account that has nothing else attached; revoke it by signing out.
2. **World-readable files.** Anything on disk that every user can read (parts of `C:\Users\Public`, `ProgramData`,
   program folders, any folder with "Users" or "Everyone" read access) is readable. Review the folders where the
   projects and tools live.
3. **Machine environment variables.** Variables set for the whole machine are seen by every account. A secret put in
   a machine variable is visible to the agent user. The allow-list in `ChildEnvironment` removes variables from the
   child process, but the agent can read the machine's list through the registry. User-level variables of the person are not visible to it.
4. **Allowed hosts.** The agent must reach the Claude API and package hosts; it can send anything it can read to any
   host the firewall allows. Without a per-user rule, it can reach all hosts.
5. **Loopback services.** A user account does not stop the agent from connecting to any service listening on
   `127.0.0.1` (the UI, a database, a local dev server) unless a firewall rule or the service's own sign-in says no.
   The UI's key (ADR 0023) is then the only protection for that port.
6. **The agent-writable hook log.** The hook writes `hook-log.jsonl`, the counters and the stall and test guards
   into the run folder, which the agent user must be able to write. The agent can edit them, so
   the log is a record of what the hook saw, not proof. The runner already refuses a run whose log is missing or empty
   while Claude Code reported turns (`ClaudeCodeRunner`), but it cannot tell a rewritten log from the real one.
   Moving the log to a place the agent can append to but not rewrite is an open question (question 4).

Not covered by any of the options here: a flaw in Windows itself, in Claude Code, or in the policy; and what the
person approves in a pull request.

## Open questions for the owner

1. **Is a second sign-in acceptable?** The agent user needs its own Claude Code sign-in. Same subscription account, or
   a separate one? How much a second concurrent session counts against the plan limits is not known here.
2. **How is the agent user started?** Storing its password for `CreateProcessWithLogon`, a scheduled task, or a Windows
   service each have different costs; this was not tried.
3. **Where does the `autopilot` executable and the toolchain live?** Both must be runnable by the agent user without
   opening the person's profile. A shared install folder is proposed.
4. **Hook log.** Is "a record, not proof" good enough, or should the log be written by a process the agent cannot touch?
5. **Firewall rule for the UI port.** Is it acceptable to add a per-user rule, and does it hold for loopback? To try first.
6. **Scope.** Should the gate's own build and test commands also move, or only the agents? The recommendation says both,
   because the gate runs the code the agent wrote. Task #886 plans the access rules (a dry run) and is separate from this one.
