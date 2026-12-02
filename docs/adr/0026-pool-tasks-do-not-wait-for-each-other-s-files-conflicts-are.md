# 0026. Pool tasks do not wait for each other's files; conflicts are resolved before the gate

## Status

accepted

## Date

2026-11-29

## Context

This record was D-023 in DECISIONS.md. Its text is kept as written there, under Decision.

## Decision

Measured on 29.11: four slots, but on average 1.9 busy. Tasks waited for each other on hot files
(`app.css` held about 14 tasks behind one), and every task was built and tested three times: the base and
the branch in the gate, and again after the merge into the integration branch, inside the merge lock that
all agents share.

Decision: before its gate a task merges the current head of the integration branch into its own branch.
A conflict is resolved in place by one implementer run; when that fails the merge is undone and the
conflict shows at the merge into the integration branch, as before. The gate then checks the files that
will be merged, so the post-merge check is skipped when the merged tree equals the gated tree
(`pool.integration.verify: changed`). `pool.overlap` is `off` by default and the default hot file list is
empty; `serial-list` stays for files that clash without a text conflict, such as numbered migrations.
The gate cache is keyed by tree, not commit, and keeps the branch's result, so the next task's base is
not built again.

Consequences: one full build per task instead of three in the common case, and the merge lock lasts
seconds. A conflict costs one implementer run instead of a whole new attempt. An unresolvable conflict
still parks the task. Alternative rejected: more hot files, which serialized the pool.

## Consequences

None recorded separately in DECISIONS.md.

## Alternatives considered

None recorded separately in DECISIONS.md.
