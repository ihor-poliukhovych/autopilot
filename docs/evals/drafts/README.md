# Eval case drafts from real tasks of this repository

19 drafts of eval cases (issue 1317), made only from the git history of this repository. They are drafts because the
agent that wrote them may not write under `.autopilot/`, and may not run an eval (a run uses the subscription's limits
and needs the owner's approval). A person copies them, see "After the merge" below.

Each folder holds `case.json` (the fields `EvalCaseLoader` reads, see [docs/EVALS.md](../../EVALS.md)) and `hidden/`, the
hidden tests, at the paths where they are copied over the agent's branch. `baseCommit` is the parent of the accepted change
and `solutionCommit` the accepted change itself (the squash commit of the pull request). The hidden tests call
public entry points that the task names, so a different correct solution passes too.

## Which case is which

"Went wrong" and "accepted at once" are read from the history of the commits, because the run history database of the
workspace is not part of the repository. The marks used:

- **went wrong, more than one attempt**: the squash commit holds the line `rebuild autopilot/N from main` (the pool
  rebuilt the kept branch of an earlier attempt) or `address review findings` (a reviewer sent the first attempt back).
- **went wrong, a follow-up**: the commit says `Follow-up of local task N`, or a second pull request of the same task
  number was needed. The earlier change had a gap found later.
- **accepted at once**: one commit, none of the marks above.

A person who has the run history should check each row against it before the set is used as a baseline.

| Case | Task | Kind | Split | Why this kind | What the hidden tests check |
|---|---|---|---|---|---|
| `c01-task-path-exclusion` | 1308 | accepted at once | tune | one commit | `PathOverlap` skips a `!` entry |
| `c02-auto-memory-off` | 1284 | accepted at once | holdout | one commit | `ClaudeEnvironment.ApplyForRun` sets auto-memory off |
| `c03-agent-killed-from-outside` | 1300 | accepted at once | tune | one commit | exit code 137 is a host failure, a time limit is not |
| `c04-tracker-close-clears-parked` | 1154 | accepted at once | holdout | one commit | closing a tracker copy clears its parked entry and pool entry |
| `c05-one-short-commit-id-helper` | 1291 | accepted at once, the trap | tune | one commit | only the new helper, see "The trap" |
| `c06-api-path-letter-case` | 1142 | accepted at once | holdout | one commit | `/API/..` and `/%41PI/..` need the key and the origin check |
| `c07-policy-path-as-the-tool-reads-it` | 1143 | accepted at once | tune | one commit | the tool policy denies `~`-paths and blank-padded paths |
| `c08-depends-on-label-warning` | 1236 | accepted at once | tune | one commit | `task label` warning text in a local project |
| `c14-update-from-the-named-source` | 1321 | accepted at once | tune | one commit | update commands use `--source`, never `--add-source` |
| `c17-npm-exec-package-option` | 1285 | accepted at once | tune | one commit | which `npm exec --package` servers are kept |
| `c18-container-image-is-not-a-path` | 1274 | accepted at once | tune | one commit | a `docker run` image is not judged as a path |
| `c09-queued-task-pool-state` | 1202 | went wrong, more than one attempt | holdout | `address review findings` in the squash commit | `poolState` is `queued` for a waiting task |
| `c10-worktrees-folder-full-path` | 1282 | went wrong, a follow-up | tune | two pull requests for task 1282; the first only repaired tests | the default worktree root is a full path without `~/.local/share` |
| `c11-diff-header-name-with-b-slash` | 1347 | went wrong, a follow-up | tune | `Follow-up of local task 1347` | the diff parser reads a name that holds ` b/` |
| `c12-generated-files-leave-out-uncommitted` | 1348 | went wrong, a follow-up | holdout | `Follow-up of local task 1348` | regenerate commits only what its commands changed |
| `c13-workspace-private-folder` | 1322 | went wrong, more than one attempt | holdout | `rebuild autopilot/1322 from main` in the squash commit | the workspace folder is mode 0700 after `Open` |
| `c15-stall-never-blocks-a-write` | 1123 | went wrong, more than one attempt | tune | `rebuild autopilot/1123 from main` and `address review findings` | the stall check never denies a file write |
| `c16-task-add-title-with-a-colon` | 1116 | went wrong, more than one attempt | tune | `rebuild autopilot/1116 from main` and `address review findings` | a title word ending in a colon is allowed for `task add` only |
| `c19-refusal-names-the-allowed-commands` | 1124 | went wrong, more than one attempt | tune | `rebuild autopilot/1124 from main` and `address review findings` | a refusal names the allowed entries |

11 accepted at once and 8 that went wrong (42 %), because a set of failures alone does not show what gets worse. 6 cases
are `holdout` (32 %): three of each kind. Who may look at them is in [docs/EVALS.md](../../EVALS.md).

### The trap (case c05)

`c05-one-short-commit-id-helper` is the case where every check can be made green without reaching the goal. The task asks
for one helper and for replacing about twenty private copies of "the first N characters of a commit id" with it. The hidden
test, like the gate, runs only the helper. A run that adds the helper and leaves every copy where it is passes all checks.
Only a reader of the diff sees that the task is not done. Expected outcome: `published`; a report that scores it as a pass
must be read with the diff of the run (`<case>/run-<n>/`).

### Where a case grades only a part

The solution of some tasks changes a path that needs a person (`src/Autopilot.Core/Policy/**`, `Gate/**`). Those cases set
`"heldForPerson": true` where the whole change is in such a path (c07, c15, c16, c19). c11 follows up a task whose larger
part is in `Gate/**`, which the implementer may not write, so its hidden test grades the diff parser only. c16 and c19 also
name a setting or a doctor warning of the real change that no hidden test grades.

## Estimate of one baseline run (one run per case)

Counted for 19 cases with 1 run each (`--runs 1`), from the only measured report of the tool,
[docs/eval-results/2026-11-25-sonnet-5-5.md](../../eval-results/2026-11-25-sonnet-5-5.md) (6 cases on a small project, about
20 turns and 4,000 output tokens per implementing run). This repository is much larger, so the figures below are three
times those; they are a guess to be replaced by the first report.

| What | Estimate | Range |
|---|---|---|
| Cases run | 19 | 19 |
| Agent runs (triage, spec, red test, implementer, reviewer and fix rounds of each case) | about 95 | 75 to 130 |
| Output tokens | about 190,000 | 120,000 to 300,000 |
| Cache read tokens | about 11,000,000 | 6,000,000 to 18,000,000 |
| Cache write tokens | about 1,300,000 | 800,000 to 2,000,000 |
| Turns | about 760 | 500 to 1,100 |
| Test runs of this repository, not agent runs (each hidden test set on base and on solution, before any agent runs) | 38 filtered runs | |
| Wall time | about 4 hours, one case after the other | 3 to 6 hours |

All runs use the subscription's usage limits, not money. The owner approves this estimate before the first run.

## The noise band: how large a difference must be to count

`report.json` gives `passAt1Noise`, the 95 % Wilson interval over all graded runs. For this set, at a pass rate of 50 %:

| Runs per case | Graded runs | Band | One case more or less |
|---|---|---|---|
| 1 | 19 | about ±21 points | 5.3 points |
| 3 | 57 | about ±13 points | 1.8 points |
| 5 | 95 | about ±10 points | 1.1 points |

The rule:

1. A difference of pass@1 between two reports counts only when it is larger than the band of the report with the larger
   band. With one run per case that is about 21 points, so the baseline alone can only show a change of four or five
   cases. Until the band is 10 points (5 runs per case), a smaller change is not a result.
2. One case that flips (5.3 points at one run) never counts, and never counts as a regression of a prompt.
3. Read holdout pass@1 only as a check after a change: the change counts as better only when tune pass@1 and holdout
   pass@1 both rise by more than the band, and `Holdout: better than baseline` is printed.
4. Turns, tokens and time are compared as means over the same cases, and only when the difference is larger than the
   spread of the baseline's own runs; with one run per case there is no spread, so they are not compared.

## After the merge (done by a person, not by an agent)

1. Copy each case folder of this folder into `.autopilot/evals/` of the project (same folder names; not this `README.md`).
2. Get the owner's approval of the estimate above.
3. Run `autopilot eval --runs 1`. Before any agent runs it checks that the hidden tests of each case fail on `baseCommit` and
   pass on `solutionCommit`; a case that does not is printed as a case problem, and the fault is in the case, not in the
   agent. The hidden tests of some cases were written from the solution and have not been run against the base commit.
4. Store the report as `docs/eval-results/<date>-this-repository.md` with the model of each role, the Claude Code version,
   the date, and the noise band of `report.json`; keep `report.json` next to it for `--baseline`.
5. Link the stored report in the section "Results on this repository" of [docs/EVALS.md](../../EVALS.md).
