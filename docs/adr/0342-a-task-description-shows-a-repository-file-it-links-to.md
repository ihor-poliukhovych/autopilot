# 0342. A task description shows a repository file it links to

## Status

accepted

## Date

2027-01-01

## Context

Only the app's own `docs/design/task-<id>-mockup.html` was shown as a preview in a task description (`GET tasks/{id}/mockup`, written by the Spec step). A task that links to another mockup or picture of the repository, for example `docs/mockups/card/Company.html`, showed raw text.

## Decision

- `GET /api/projects/{key}/tasks/{id}/repo-file?path=<relative path>` serves one file of the project's repository. The description shows
  it as a preview (the drawing, the path, "Enlarge", "Open the file"); a file that is missing shows the path and "This file is not in the
  repository."
- The file is read through git (`GitClient.TryReadBlobAtAsync`, libgit2) from the task's newest run branches first and then the base
  branch, never from the working folder. The first branch that has the file wins.
- Only a path that the saved description of this task links to is served (a Markdown link whose target is exactly that path).
- Refused with 404: a path that is empty, absolute, has a backslash or a colon, has an empty, `.` or `..` segment or a `.git` segment
  (any case), an extension other than `.html`, `.png`, `.jpg`, `.gif` or `.webp`, a path that is not a file in the commit, and a symbolic
  link (tree mode 120000, also when a folder on the path is one). A file larger than `TaskAttachments.MaxBytes` (the limit of task images)
  is refused with 413.
- Every answer carries `TaskMockups.Policy` (`default-src 'none'`, no `script-src`, `sandbox`, `frame-ancestors 'self'`) and
  `X-Content-Type-Options: nosniff`. HTML is shown only in an `<iframe sandbox>` without `allow-scripts`; "Enlarge" opens the same frame in a window over the page.
- The task's own mockup keeps its endpoint and is not changed.

## Consequences

- A description can make the server read files of the repository, but only the ones it names, only these types, and only what git holds
  on a branch of the task or the base branch.
- A file that a branch changed to a symbolic link is refused even when the base has a regular file.
- A repository libgit2 cannot open gives 404 for every file.

## Alternatives considered

- Reading the file from the working folder: rejected, it would show uncommitted or foreign files and follow symbolic links.
- Serving any repository path under the documented extensions: rejected, a description could make the server read files it never names.
- Serving the HTML inline in the page: rejected, only a sandboxed frame under the mockup policy keeps scripts and requests out.
