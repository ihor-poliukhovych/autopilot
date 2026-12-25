# 0267. With gate.scope ci a changed web file runs only the tests of the site

## Status

accepted

## Date

2026-12-25

## Context

Issue 940. ADR 0236 narrows the test projects to the classes that cover a changed C# class. Every other file switched the class
filter off for every test project of the plan. One changed `.js` or `.css` file of the site therefore ran the whole CLI,
Diagnostics and Web tests, and with a changed Core class in the same task also the whole Core, Azure DevOps and Claude Code
tests, which cannot see a file of the web project. Such a gate took 30 to 40 minutes. The owner approved a smaller selection for
these files.

## Decision

With `gate.scope: ci` only, two kinds of files are mapped to test classes: `.js`, `.mjs`, `.css` and `.html` under `wwwroot/` of a
project that has a test project named after it (the owning test project), and `.js` and `.mjs` of a test project (harnesses and
their fixtures). Every other file that is not C# behaves as before.

- Only the test projects that depend on the owning project are searched. The others keep the class filter from the C# changes of
  the task, or do not run.
- A class covers the file when its code names the file (with its extension; a harness also without it), names a harness that
  loads it, or names a script that imports it, directly or through other scripts (`index.html` is also named by a request of
  `/`). It also covers it when it is named after the
  file (`<Name>Tests`, `<Name>PageTests`, ...), when it lists the site folder, or when it uses a type that does one of these (a shared
  helper). Comment lines do not count.
- The owning test project runs whole when none of its classes names the file or a harness that loads it. A match through an
  import alone is not enough.
- It also runs whole when the class filter would be longer than 7000 characters (cmd.exe takes 8191).
- A file name without extension is not searched for: `app`, `pool` or `tasks` match route names and words, and every harness and
  test of the site writes the extension.
- The gate log says for each project that runs without a filter why.

## Consequences

- A change of a page no longer waits for the tests of projects that do not read it.
- A page change that breaks something the rule does not connect to the file (a test that reaches the site in a way not listed
  above) is found by the CI of the pull request, which must be green before the merge (ADR 0236), or by the daily full run
  (ADR 0266), not by the gate.
- A widely imported module still selects a large part of the site's tests, sometimes all of them.
- The rule reads names in source text. A test that builds a file name from parts is not found by name.

## Alternatives considered

- Run the owning test project whole for every web file: simpler, but it keeps the long Web run that the issue is about.
- Also narrow other non-C# files (project content, schemas, migrations) to the dependents of their project: rejected, not part
  of the approval.
