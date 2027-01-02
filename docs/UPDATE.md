# Updating Autopilot

Autopilot installs from NuGet.org and updates from it. `autopilot update` installs the newest
release (`dotnet tool update --global Autopilot`) and never runs by itself: nothing is installed
until you run it. The path through your clone (`git pull`, `dotnet pack`, `dotnet tool update`) is
the fallback, `autopilot update --from-clone`; the rest of this page describes it.

## Updating from the package feed (the default)

```powershell
autopilot update --check    # asks NuGet.org for the newest stable release and compares it with this build
autopilot update            # dotnet tool update --global Autopilot --source https://api.nuget.org/v3/index.json
```

- The check is one plain `GET https://api.nuget.org/v3-flatcontainer/autopilot/index.json` (the list of
  published versions). No body, no sign-in, no project data. A pre-release is never offered. A build of the
  same number with a pre-release part (`1.0.0-main.55`) counts as older than the release `1.0.0`.
- It refuses while a pool or a job runs, and `--wait` and `--force` work as below. It keeps the package of the
  running version in `updates/previous/` and goes back to it when the install fails (rollback as in step 8 below).
- A copy that was not installed as a global .NET tool is told the command to run.
- `--from-clone` (or `--clone <folder>`, which also chooses the clone) uses the steps below instead.
- At most once a day, when the full test suite is green on `main`, the next patch version is published (the highest stable
  tag `vX.Y.Z` gives `X.Y.(Z+1)`), so a change on `main` can be up to a day or more away from a release; a minor or major
  bump is a hand-pushed tag `vX.Y.0`. See
  [ADR 0266](adr/0266-the-full-tests-run-once-a-day-and-only-a-green-commit-is-published.md) and
  [ADR 0196](adr/0196-autopilot-is-installed-and-updated-from-nuget-org-with-a-release-per-version-tag.md).
- The banner, the Update button of the UI and `autopilot pool self-update` use the same source as `autopilot update`:
  the newest release on NuGet.org, unless the clone is asked for (`--from-clone`, `--clone`), a clone was chosen in
  Settings (and is remembered in the workspace), or the running build is a clone build (its version has a `-main.`
  part, such as `1.0.0-main.1942`). In feed mode the banner says *Release 1.0.1 is available* with a link to the release
  notes, and the daily check is the same single `GET` of the version list as `autopilot update --check`; Update runs
  `dotnet tool update --global Autopilot`. In clone mode everything below applies: the banner counts commits behind
  `main` and Update builds from the clone. The sections *The check*, *The banner* and steps 2 to 8 of *What Update
  does* describe the clone mode; the wait, pause and restart of step 1 and step 9 are the same in both.

## The version and the commit

The footer of every page and the Settings group **Autopilot version** show
`Autopilot 1.0.0 (abc1234)`: the version number and the short commit the build came from.
The commit is embedded at build time. `autopilot update --check` prints the same.

A build made without git (a source archive) has no commit; it cannot compare itself with
`main`, and the check says nothing.

## The check

- The page asks GitHub for the **head commit of `main`** at most once a day, when you open it.
  **Check for updates** in Settings asks at once.
- The request is a plain `GET https://api.github.com/repos/ihor-poliukhovych/autopilot/commits/main`.
  If the head is not your commit, one more `GET .../compare/<your commit>...<head>` fetches the
  list of new commits. No body, no cookies, no sign-in. The only value in the address is a commit
  of the public repository; no project, path, task or user data is sent. GitHub sees the address of
  the computer, as with any web request.
- Offline, rate limited or an answer it cannot read means silence: no banner, no error. The failed
  attempt also counts as today's check, so an offline computer does not retry on every page.
- **Switch it off:** untick *Check for a new release once a day* (in clone mode: *Check for new commits of main once a day*) in Settings, **Autopilot
  version**. Nothing is sent after that, except when you press *Check for updates* or run
  `autopilot update`. It is a workspace setting (`update.check`) and applies to every project.
- The finding is kept in the workspace (`update.latest`, `update.checkedAt`); nothing is written to a repository.
- A finding holds the commit it was compared with. Another build (after an update or a rebuild) never shows it:
  the page drops it and checks again at once.

## The banner

When `main` has commits the installed build does not, a quiet strip under the tabs says
*N commits behind main. What's new* (a link to GitHub's comparison), lists the subjects of the new
commits, newest first, and shows an **Update** button. The `×` hides it until the page is opened again.

## What Update does

1. **Offers a choice while work runs.** If any project has a run, a job or a pool that still beats, the
   popover shows what runs (project, running agents, tasks) and two buttons instead of a refusal:
   - **Pause, update when the agents finish** (recommended): pauses the pool the way Pause does on the Pool page
     (no new task starts), waits until the running agents end (live count, **Cancel** link), updates, then
     lifts the pause and starts the pool run again. **Cancel** resumes the pool and updates nothing.
   - **Update now, stop the agents**: asks first and names what is lost (the running agents stop; their tasks start
     again from the last step they finished). Then it waits for a merge into the integration branch or its
     post-merge check, if one is in progress, uses "pause now" (the agents stop and their work is saved), updates and
     starts the pool run again.

   The pool run starts again the way it was started: `pool run` records its program, project and options
   (`pool.runCommand.<project>` in the workspace). If that record is not the run that is going (it was started by
   something else), the popover says so before the update, and after it shows the exact command to start the pool
   yourself; the pause is lifted so that command does not stop at once. A pool a person had paused before stays paused.
   On Windows the helper script that installs the update starts the pool runs after it. Nothing is stopped by a
   guessed process id: the pool ends by itself; only when it does not end within 90 seconds is the recorded process of
   its run (the holder of the project's run lock) stopped, never during a merge. Every step is in the log of the popover
   (`updates/pool-update.log`). A job (not a pool) is waited for in both choices.
   `autopilot update` on the command line refuses while work runs and names both flags (below).

   **The environment of the pool, `pool.startCommand` (ADR 0293).** The recorded command holds the program and its
   options, never the environment variables of the shell that started the pool. A pool a person starts through a
   script that first sets variables (a test database, a test filter) would come back without them. A project can name
   that script in its settings:

   ```json
   { "pool": { "startCommand": "start-pool.sh" } }
   ```

   **What is accepted**

   - The **plain name of a file directly in the project's folder** in the Autopilot workspace
     (`<workspace>/projects/<key>/`): no folders, no path, no `:`, `=` or quotes, no command line. The file is a
     regular file, not empty and not a link. The project's folder itself may be a link. Any error while it is
     checked refuses it.
   - On Linux and macOS it must be executable, and the interpreter of its `#!` line must exist. On Windows it must
     be a `.cmd`, `.bat` or `.exe` file.
   - It is read only from the workspace settings. `project add` and `project import-local` never copy the key from the
     repository's `.autopilot/autopilot.json` (a value the workspace already has is kept), because agents write to
     the repository and the script runs outside the sandbox.

   **Who uses it.** Every start Autopilot makes by itself: after `update --wait`, `update --force` and Update on the
   site, the auto-start when a task is queued, the pool watchdog of the UI, and the resume after a usage limit (ADR 0344,
   [POOL.md](POOL.md)). The script runs with the repository
   folder as its working directory and gets no arguments. It is checked right before every start.
   `pool self-update` starts the new build's own program, which your script does not, so it does **not** start such a
   pool: it holds it paused and says so.

   **When the settings cannot be read** (a file half written, or with an error), that one start is skipped and the
   reason is logged (for the resume after a usage limit it is in the Inbox). No pause is
   stored: the next automatic start tries again.

   **Two updates at once.** A pool paused by several updates is started by the last one to end. A pause left by an
   update that did not finish (a closed terminal) is lifted by the next update.

   **When it cannot start.** With the settings read and the script refused or failing, the pool is **not** started with the plain `pool run`. It stays paused, with the reason
   on the Pool page (`Not started automatically: ...`), and no automatic start or scheduled start lifts that pause.
   It ends when a person starts the pool (your script, or `pool run`) or presses Resume. After an update the output
   and `pool-update.log` name the project, the reason and what to run.

   **In your script**

   - Its output is kept nowhere (on Windows it runs in a window of its own or a hidden one). Redirect to a file in
     the script if you want to keep it; Autopilot keeps none, so that no environment value lands in a file of ours.
   - A script that exits with an error within three seconds and before any pool run holds the pool, with the exit code
     as the reason.
   - A **non-ASCII path** (the workspace folder, the script's name or the repository) is not supported on Windows: the
     batch files that start the script are UTF-8 and `cmd.exe` reads them in its own code page.
   - On Windows the auto-start and the watchdog write a two-line `.pool-start.cmd` next to your script and start that.
   - **On Windows use full paths** for the programs you call. The script is started with
     `NoDefaultCurrentDirectoryInExePath=1`, so a bare name is not looked up in the repository.

   **The watchdog without a start script.** It starts the saved command of the dead run (the same `--until`, `--limit`,
   `--release`, `--integration-branch` and `--link-tasks`). The run saves its command, with its stop time as a
   date and time, once it holds the project lock, so a second `pool run` that is refused changes nothing. If that stop time
   has passed, even when the run kept working past it, the watchdog starts nothing and writes one line in `pool.log` (once
   for each reason). A run restarted this way counts its `--limit` again from zero: the tasks the dead run took are not
   counted. The restart is always `--unattended`, also when the dead run was not, because nobody watches it. With no saved
   command it runs a plain `pool run --unattended`.

   Without the setting the pool restarts as before, and the output says: "The pool of project `<key>` was started
   without the environment of the earlier run" with how to start it by hand. Autopilot never writes values of
   environment variables to a file, a log or the database.

   **Not covered**

   - Whoever can write to the project's folder can change the script, also between the check and the start.
   - A scheduled start, the Run button of the Pool page and your own `pool run` run the plain
     command, without the environment of your script.
   - The limit, stop time, release and integration branch of the earlier run are not passed to the script. Write them into the
     script if you need them.
   - The script must call `pool run --unattended`. A run without it schedules no start at the next usage limit.
   - On Windows the update helper starts the script later than the check: a script refused in between may still start.
   - On Linux the script inherits an ignored `SIGPIPE`, so a pipeline inside it such as `yes | head -1` sees a write
     error instead of being ended.
2. **Finds the clone** the build came from. The path of the clone is embedded when the tool is built
   (`AutopilotSourceRoot` in the assembly). You can choose another clone in Settings (or
   `autopilot update --clone <folder>`); that choice is remembered in the workspace and wins.
3. **Checks the clone:** it exists, is a git checkout, is on `main`, and has **no local changes**.
   Otherwise it stops before touching anything (see below).
4. **Pulls:** `git pull --ff-only origin main`.
5. **Packs:** `dotnet pack src/Autopilot.Cli -c Release -o <workspace>/updates/<version>
   -p:Version=<version>`. The version comes from the highest stable release tag `vX.Y.Z` reachable from the
   pulled commit (pre-release and other tags are ignored): `X.Y.(Z+1)-main.<commits since the tag>`, for example
   `1.1.21-main.3` three commits after `v1.1.20`, and the release number itself (`1.1.20`) at the tagged commit.
   Without a reachable tag, or if git fails, it falls back to `<number>-main.<total commit count>`. Each commit
   gets its own, higher version, so `dotnet tool update` always sees a change.
6. **Keeps the running version:** the package of the running version is copied from the .NET tool
   store to `updates/previous/`.
7. **Installs:** `dotnet tool update --global Autopilot --version <new> --source <updates/version> --allow-downgrade`.
   The flag is needed because a build installed from the README is plain `0.1.0`, which ranks above
   `0.1.0-main.N`; without it the first update would be refused as a downgrade.
8. **Rolls back on failure.** It checks `dotnet tool list --global`. If the old version is still there,
   it says so. If not, it installs the kept package again. If that fails too, the message gives the exact command.
9. **Restarts** the UI so the page runs the new build, and shows the progress and the log.

The log of the last update is `updates/update.log` in the workspace.

### Other Autopilot programs of the install

Before it installs, the update looks for other running programs of this install: a long `autopilot doctor`
or its test hosts hold files in the tool store, and `dotnet tool update` would fail on them and roll back. It
writes each one to the log and the progress (process id, start time, command line), then waits for them to end,
for up to 15 minutes. It never stops a program it did not start. If they are still there after the wait, nothing
is installed and the message lists them; let them finish, then run the update again. The UI process the
update stops itself, and the update's own process, are not counted.

A program can also start in the moment between that look and the install (another client starting a pool run, for
example). If the install fails, the update looks again, names what it finds, waits for it and tries once more, up
to three tries in all, before it puts the previous version back. On Windows the helper script retries the same way
(three tries, 20 seconds apart).

### Where it cannot run: the commands instead

It does not fail; it shows what to run yourself:

```powershell
cd <your clone>
git pull --ff-only origin main
dotnet pack src/Autopilot.Cli -c Release -o artifacts
dotnet tool update --global Autopilot --source artifacts
```

This happens when: the clone is unknown or gone, the folder is not a git checkout, the clone is on
another branch, the copy was not installed as a global .NET tool (a packaged app, another folder), or
`git` cannot read the clone. **Local changes in the clone are refused** (nothing is pulled): commit or
stash them. A failed `git pull` (not a fast-forward) or a failed `dotnet pack` stops before the tool is
touched; the installed version stays as it was.

### Windows

Windows locks the files of a running program, so a tool cannot replace itself while it runs.
Pull and pack run inside Autopilot; the install is then finished by a small script
(`updates/update.cmd`). Autopilot starts it and exits; the script waits for Autopilot to close (and
stops a running UI), runs `dotnet tool update`, puts the old version back if that fails, writes the
result to `update.log` and starts the UI again. The page reconnects and shows the result. On macOS
and Linux the install runs inside Autopilot and the UI then restarts itself (`autopilot ui restart`). A UI that
runs as the systemd unit of `autopilot ui install` is restarted by systemd, so only one is left.

## From the command line

```powershell
autopilot update --check             # is there a newer release on NuGet.org? installs nothing
autopilot update                     # install the newest release
autopilot update --from-clone        # build the head of main in your clone and install that
autopilot update --clone <folder>    # the same, and remember this clone
autopilot update --wait             # pool running: pause it, wait for the agents, update, start the pool again
autopilot update --force            # pool running: stop the agents (waits for a merge), update, start the pool again
```

`autopilot update` prints each step. Exit code `0` means updated (or, on Windows, handed to the
script); `1` means refused, failed, rolled back or "run these commands yourself". `--check`
exits `0` unless the command line is wrong. Both ask GitHub even when the daily check is off,
because you asked.

## Trust

A release from NuGet.org is a package built by the release workflow of this repository from a commit of main or a version tag
and pushed with a short-lived key (NuGet trusted publishing); NuGet.org signs the package. With `--from-clone`
there is no release and no signature. What you install is whatever is on `main` of your clone after
`git pull`, built on your computer: the same trust as pulling and building by hand. The check only
reads public commit data from GitHub and never downloads code; code comes from `git pull` of the
remote of your own clone.

## Not covered

- Updating without a click (out of scope on purpose).
- Installing on a computer where `dotnet` or `git` is missing (see [GETTING-STARTED.md](GETTING-STARTED.md)).
- Not tested on a real machine here: the GitHub calls, macOS and Linux, and the Windows script run end to end.

## Upgrading

```powershell
autopilot update                               # the newest release from NuGet.org
# or by hand:
dotnet tool update --global Autopilot
# from a clone instead: autopilot update --from-clone, or in your clone
#   dotnet pack src/Autopilot.Cli -c Release -o artifacts
#   dotnet tool update --global Autopilot --source artifacts
```

The workspace database is upgraded by the newest Autopilot that opens it, and an older one refuses to
touch it. If a command stops with *"The workspace database <path> has migration N ('name'), which this build of Autopilot
does not have."*, an old global tool is running against a database that a newer build
(for example the web UI or the pool from your clone) already upgraded. Update the global tool as above and
run the command again; nothing in the database needs repairing. Pause the pool and wait before an update
(see [Restarting the pool or the site](POOL.md#restarting-the-pool-or-the-site)).
