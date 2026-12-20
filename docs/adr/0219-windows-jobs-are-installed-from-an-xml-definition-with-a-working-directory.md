# 0219. Windows jobs are installed from an XML definition with a working directory

## Status

accepted

## Date

2026-12-18

## Context

Saving the "GitHub issues" block in Settings reinstalled the Windows job of the `github-intake` schedule from the web
server without a working directory. Every start then failed at once with `0x80070002` and recorded no run, so nothing
showed it (#732). `schtasks /Create /TR` cannot write a working directory, and the CLI and the web server each built
their own command line.

## Decision

1. **XML install.** A job that carries a working directory is installed with `schtasks /Create /XML` from a task
   definition (trigger, program, arguments, `<WorkingDirectory>`). A job without one keeps the `/TR` command line, so
   existing callers and their argument lists are unchanged.
2. **One program and one folder.** `JobDefaults.CommandLine` builds the program line and `JobDefaults.WorkingDirectory`
   gives the folder (the workspace folder). The CLI and the web server both use them for the night schedule, its
   catch-up, keeper and resume jobs, and the prompt schedules.
3. **Doctor.** `doctor` warns about a job with no working directory, and about a job whose last start result is an
   error code while no run was recorded for it. The line names the command that installs the job again.

## Consequences

Good: a job saved from Settings starts like one made by the CLI, and a job that cannot start is named by `doctor`.

Bad: the last result is read by column position from the CSV listing of `schtasks`, because its headers depend on the
language of Windows. Cron has no working directory or result, so it is not checked.

## Alternatives considered

- Wrap the program in `cmd /c cd <folder> && ...` inside `/TR`: fragile quoting, and the job shows no working directory.
- Register the task through the Task Scheduler COM API: a new dependency for one field.
- Only fix the web server's program path: the job would still start in the system folder.
