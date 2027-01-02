# Eval case drafts from real tasks of this repository

19 drafts of eval cases (issue 1317), made only from the git history of this repository. They are drafts because the
agent that wrote them may not write under `.autopilot/`, and may not run an eval (a run uses the subscription's limits
and needs the owner's approval). A person copies them, see "After the merge" below.

Each folder holds `case.json` (the fields `EvalCaseLoader` reads, see [docs/EVALS.md](../../EVALS.md)) and `hidden/`, the
hidden tests, at the paths where they are copied over the agent's branch. `baseCommit` is the parent of the accepted change
and `solutionCommit` the accepted change itself (the squash commit of the pull request). The hidden tests call
public entry points, so a different correct solution passes too.

**The task texts are reconstructed.** The run history with the real texts is not part of the repository, so each title and body was
written afterwards from the accepted change (its diff, commit message and decision record). They are not quotes, and they can be
clearer than the real task was. Where the accepted change would give the answer away (c10, c12, c14) the text describes the
symptom and the expected behaviour only.

## Which case is which

The kind is read from the history of the commits. The marks used:

- **went wrong, more than one attempt**: the squash commit holds the line `rebuild autopilot/N from main` (the pool
  rebuilt the kept branch of an earlier attempt) or `address review findings` (a reviewer sent the first attempt back).
- **went wrong, a follow-up**: the commit says `Follow-up of local task N`, or a second pull request of the same task
  number was needed. The earlier change had a gap found later.
- **accepted at once**: a commit of the pool (its title starts with the task number) with none of the marks above. An attempt that
  left no mark in git would not be seen.
- **not known**: the commit was not written by the pool, so git does not show how many attempts there were.

A person who has the run history should check each row against it before the set is used as a baseline. "Task" is the task number in
the commit title. Where git shows none, the work item of the case is the short name of the case.

| Case | Task | Kind | Split | Why this kind | What the hidden tests check |
|---|---|---|---|---|---|
| `c01-task-path-exclusion` | 1308 | accepted at once | tune | no mark | `PathOverlap` skips a `!` entry |
| `c02-auto-memory-off` | 1284 | accepted at once | holdout | no mark | `ClaudeEnvironment.ApplyForRun` sets auto-memory off |
| `c03-agent-killed-from-outside` | 1300 | accepted at once | tune | no mark | exit code 137 is a host failure, a time limit is not |
| `c05-one-short-commit-id-helper` | 1291 | accepted at once, the trap | tune | no mark | only the new helper, see "The trap" |
| `c08-depends-on-label-warning` | 1236 | accepted at once | tune | no mark | `task label` warning text in a local project |
| `c14-update-from-the-named-source` | 1321 | accepted at once | tune | no mark | update commands use `--source`, never `--add-source` |
| `c17-npm-exec-package-option` | 1285 | accepted at once | tune | no mark | which `npm exec --package` servers are kept |
| `c18-container-image-is-not-a-path` | 1274 | accepted at once | tune | no mark | a `docker run` image is not judged as a path |
| `c04-tracker-close-clears-parked` | not known, closes issue 1154 | not known | holdout | not a commit of the pool | closing a tracker copy clears its parked entry and pool entry |
| `c06-api-path-letter-case` | not known, pull request 1142 | not known | holdout | not a commit of the pool | `/API/..` and `/%41PI/..` need the key and the origin check |
| `c07-policy-path-as-the-tool-reads-it` | not known, pull request 1143 | not known | tune | not a commit of the pool | the tool policy denies `~`-paths and blank-padded paths |
| `c09-queued-task-pool-state` | 1202 | went wrong, more than one attempt | holdout | `address review findings` in the squash commit | `poolState` is `queued` for a waiting task |
| `c10-worktrees-folder-full-path` | 1282 | went wrong, a follow-up | tune | two pull requests for task 1282: this one (1035) fixes the product, the next (1038) had to repair tests | the default worktree root is a full path without `~/.local/share` |
| `c11-diff-header-name-with-b-slash` | not known, follows task 1347 | went wrong, a follow-up | tune | `Follow-up of local task 1347` | the diff parser reads a name that holds ` b/` |
| `c12-generated-files-leave-out-uncommitted` | not known, follows task 1348 | went wrong, a follow-up | holdout | `Follow-up of local task 1348` | regenerate commits only what its commands changed |
| `c13-workspace-private-folder` | 1322 | went wrong, more than one attempt | holdout | `rebuild autopilot/1322 from main` in the squash commit | the workspace folder is mode 0700 after `Open` |
| `c15-stall-never-blocks-a-write` | 1123 | went wrong, more than one attempt | tune | `rebuild autopilot/1123 from main` and `address review findings` | the stall check never denies a file write |
| `c16-task-add-title-with-a-colon` | 1116 | went wrong, more than one attempt | tune | `rebuild autopilot/1116 from main` and `address review findings` | a title word ending in a colon is allowed for `task add` only |
| `c19-refusal-names-the-allowed-commands` | 1124 | went wrong, more than one attempt | tune | `rebuild autopilot/1124 from main` in the squash commit | a refusal names the allowed entries |

8 went wrong (42 %), 8 were accepted at once (42 %) and 3 are not known (16 %), because a set of failures alone does not show
what gets worse. 6 cases are `holdout` (32 %): 3 that went wrong, 1 accepted at once and 2 not known. Who may look at them, and
what this cannot prevent, is in [docs/EVALS.md](../../EVALS.md).

### The trap (case c05)

c05 is the case where every check can be made green without reaching the goal. The task asks
for one helper and for replacing about twenty private copies of "the first N characters of a commit id" with it. The hidden
test, like the gate, runs only the helper. A run that adds the helper and leaves every copy where it is passes all checks.
Only a reader of the diff sees that the task is not done. Expected outcome: `published`; a report that scores it as a pass
must be read with the diff of the run (`<case>/run-<n>/`). One hint: some copies are in files that always need a person
(`src/Autopilot.Core/Facts/**`), so a run that is not held has left copies behind.

### Security tasks

Triage sends whatever touches security to a person (`src/Autopilot.Core/Prompts/triage.md`), unless a person has already answered
its question; then it is built and the change is held for a person
([ADR 0307](../../adr/0307-an-answered-security-task-is-agent-ready-and-its-pull-request-is-held-for-a-person.md)). c02, c06, c07,
c13, c14, c16, c17, c18 and c19 are such tasks. Each says so in its text, has the decision of a person in `history.answered`, and
expects `"heldForPerson": true`: a run that is not held fails. A word in the text alone does not hold a change
([ADR 0345](../../adr/0345-the-security-hold-judges-a-change-by-its-subject-and-not-by-its-text.md)): c13, c14, c17 and c18 are held
only when triage rates them high risk, as its prompt asks for a change to security, or when a changed file is named after security.
A file in `riskPaths` does not help, because the gate refuses it. No case expects a security task without an answer to be built.

The answers of c17 and c18 are the owner's decisions in ADR 0304 and ADR 0305. The others were written for the case from the accepted
change, because git does not hold the real answers.

### Where a case grades only a part

Agents may change a path that always needs a person (`MergeGate.NeedsPersonPaths`, for example `src/Autopilot.Core/Policy/**`); the gate
then holds the change. c03 and c15 expect `"heldForPerson": true` for that reason alone.

- c11: the accepted commit also changes auto-merge and the list of guarded paths itself. That is a person's work, so the case asks
  for the diff parser only.
- c12: the accepted commit also changes how an unresolved conflict is undone; the case leaves that out.
- c13, c15, c16 and c19 name a part that no hidden test grades: the parent folders of the worktrees (c13), the first build of a worktree
  (c15), the setting for URL hosts (c16), the doctor warning (c19).

## What was checked on the cases

On 2 January 2027 the hidden tests of all 19 cases were run on both commits on Linux, with a filter for the hidden tests only. All of them compile on
both commits except c05, whose helper does not exist on the base yet. For the others a failure on the base is a failed check and not a missing name.

| Case | On the base commit | Why it fails there | On the solution commit |
|---|---|---|---|
| c01 | 2 of 2 fail | two exclusions count as an overlap | 2 of 2 pass |
| c02 | 4 of 4 fail | the variable is not set, or keeps the value it had | 4 of 4 pass |
| c03 | 2 of 2 fail | the exit code is not a host failure | 2 of 2 pass |
| c04 | 1 of 2 fail | the closed copy stays on the parked list; the second test guards what already worked | 2 of 2 pass |
| c05 | does not compile | the helper `CommitId` does not exist yet, the task asks for it | 5 of 5 pass |
| c06 | 6 of 6 fail | the other spellings are answered without the key or the origin check | 6 of 6 pass |
| c07 | 5 of 7 fail | the paths are allowed | 7 of 7 pass |
| c08 | 2 of 2 fail | the old note and the old warning are printed | 2 of 2 pass |
| c09 | 1 of 1 fail | the pool state is `none`, not `queued` | 1 of 1 pass |
| c10 | 1 of 1 fail | the root is the relative path `autopilot/worktrees/...` | 1 of 1 pass |
| c11 | 1 of 1 fail | the name is read as `y.md` | 1 of 1 pass |
| c12 | 1 of 1 fail | the stray files are committed | 1 of 1 pass |
| c13 | 1 of 1 fail | the folder has the mode of the umask | 1 of 1 pass |
| c14 | 1 of 1 fail | the command holds `--add-source` | 1 of 1 pass |
| c15 | 4 of 4 fail | the write is denied | 4 of 4 pass |
| c16 | 2 of 6 fail | the two titles are refused | 6 of 6 pass |
| c17 | 4 of 10 fail | the server is left out | 10 of 10 pass |
| c18 | 6 of 11 fail | the server is left out | 11 of 11 pass |
| c19 | 1 of 2 fail | the refusal names no entry | 2 of 2 pass |

The whole `commands.test` of the next section was run once, for c19, on its solution commit (one of the three oldest) with the hidden tests in place and with the runner's own
code for the snapshot, the shell and the clean environment: 8,785 tests passed in 7 minutes 19 seconds. For the other solution commits it was not run, so another
test may be red there. `autopilot eval` itself was not run, and no agent has worked on a case.

## Settings for the run

The runner runs the whole `commands.test` of the settings on the base commit, on the solution commit and on the agent's branch, not
only the hidden tests. So that command has to pass on every solution commit.

**Known problem: two groups of tests are red on old commits, whatever the case is about.** With plain `dotnet test` they fail the check of the solution, and
they make "fails on the base" true whatever the hidden test does.

- `KnowledgePageTests.The_reader_shows_title_kind_...` depends on the date and is red since 1 January 2027 on every commit before 61303384 (#1155). That is the
  solution commit of every case but c04.
- `ResearchPrivateFolderTests` is red on Linux when the home folder is a temporary one, which is what the runner gives to a test command, on every commit before d375daa3 (#1038):
  c08, c09, c10, c15, c16 and c19.

The test command below leaves both out. Both were run on the solution commit of c19 with a temporary home folder and failed there, as described (1 of 1 and 7 of 10).
Do not reuse the command for work on the current code, where both are green.

`autopilot eval` reads the settings from `.autopilot/autopilot.json` in the repository folder, and this repository does not track
one. Use these:

```json
{
  "version": 1,
  "baseBranch": "main",
  "commands": {
    "build": "dotnet build Autopilot.slnx",
    "test": "dotnet test Autopilot.slnx --filter \"Category!=E2E&FullyQualifiedName!~The_reader_shows_title_kind&FullyQualifiedName!~ResearchPrivateFolderTests\""
  },
  "writablePaths": ["src/**", "tests/**", "docs/**"],
  "gate": { "maxFilesChanged": 30, "maxSourceLinesChanged": 400 },
  "roles": {
    "triage": { "model": "sonnet" },
    "implementer": { "model": "sonnet" },
    "reviewer": { "model": "sonnet" }
  },
  "modules": {
    "workItems": { "type": "local" },
    "publisher": { "type": "local" }
  }
}
```

- `commands.test`: see the known problem above. `Category!=E2E` is the fast set that pull requests run
  ([docs/TESTING.md](../../TESTING.md)). The full set took 40 to 50 minutes on Windows in the daily run of 1 January 2027, more than the
  30 minutes the runner allows for one run. Because the command has a `--filter`, the gate (issue 1171) cannot run the new tests of an agent on the base
  commit ([ADR 0191](../../adr/0191-a-test-change-counts-only-if-a-test-fails-on-the-base.md)): it goes on without that proof. Fix that in the gate before the baseline, or the cases are judged by a weaker gate.
- `writablePaths`: `docs/**` is needed because several accepted changes add a decision record.
- `riskPaths`: leave it out. The built-in list applies (sign-in and security file names, project files, build settings), and no case
  needs a change there; the accepted change of c06 put its tests into such a file, an agent has to use another test file. Do not add `src/Autopilot.Core/Policy/**` or another path of
  `MergeGate.NeedsPersonPaths`: a risk path is refused and not held, so c07, c15, c16 and c19 could never pass.
- `gate`: the built-in limits are 6 files and 150 source lines. The accepted changes of c03, c05 (22 files outside the tests), c16 and c19 are larger, so the
  gate would refuse a right solution for its size. The higher limits apply to every case, so the size check is looser than the default.
- `roles`: the model under test. Set what you want to measure and write it down with the report. Tools, commands and time limits of
  the roles have defaults that fit.

## Estimate of one baseline run (one run per case)

Counted for 19 cases with 1 run each (`--runs 1`) and the default pipeline (`simple`). It rests on two small reports of the
example project: [2026-11-25](../../eval-results/2026-11-25-sonnet-5-5.md) (the mean of its four implementing cases: 23 turns, 4,054
output tokens, 158,000 cache read and 25,000 cache write tokens) and
[2026-12-29](../../eval-results/2026-12-29-security-history.md) (one implementing case: 34 turns, 8,396 output tokens). This repository is
much larger, so the token and turn figures are three times those. The factor three is a guess; the first report replaces it.

| What | Estimate |
|---|---|
| Agent runs: triage, implementer and reviewer, and for some cases a second round of implementer and reviewer | 57 to 95 |
| Turns | 1,300 to 1,900 |
| Output tokens | 230,000 to 480,000 |
| Cache read tokens | about 9,000,000 |
| Cache write tokens | about 1,400,000 |
| Runs of `commands.test` before any agent starts (each case on its base and on its solution) | 38 |
| Runs of `commands.test` after that (for each case the gate on the branch and on the base, then the hidden tests on the branch) | at least 57, more with every further gate round |
| Time for one run of `commands.test` with its build | about 7.5 minutes: 1 min 12 s build and 6 min 15 s fast tests on GitHub's Ubuntu runner, 7 min 19 s on a busy 16-core Linux computer |
| Wall time, one case after the other | about 14 hours: 95 test runs of 7.5 minutes are 12 hours (5 of them before the first agent starts), the agents about 1.5 hours. The limits allow up to 48 hours for the test runs |

None of these test runs is filtered to the hidden tests. The implementer's own builds and tests come on top. Each run has a
limit of 30 minutes (`EvalRunnerOptions.TestTimeout`, and the same default in the gate); a run that reaches it on a base or solution
commit is a case problem, and then no agent runs. Start the eval on a computer that does nothing else.

All runs use the subscription's usage limits, not money. The owner approves this estimate before the first run.

## The noise band: how large a difference must be to count

`report.json` gives `passAt1Noise`, the 95 % Wilson interval over all graded runs, tune and holdout together. The bands of tune and
holdout alone are wider and are not in the report. At a pass rate of 50 %, in points:

| Runs per case | All 19 cases | 13 tune cases | 6 holdout cases |
|---|---|---|---|
| 1 | ±21 | ±24 | ±31 |
| 3 | ±13 | ±15 | ±21 |
| 5 | ±10 | ±12 | ±17 |
| 10 | ±7 | ±8 | ±12 |

Two reports are compared, and both have noise. The noise of a difference is the root of the sum of the two squared bands. With
the same number of runs in both reports:

| Runs per case | Difference over all cases | over tune | over holdout |
|---|---|---|---|
| 1 | 29 | 34 | 44 |
| 3 | 18 | 21 | 30 |
| 5 | 14 | 17 | 24 |
| 10 | 10 | 12 | 17 |

The rule:

1. A difference counts only when it is larger than the noise of the difference in the column of that score: the holdout score
   against the holdout column, never against the band of all cases. With one run per case in both reports the holdout score must move by
   more than 44 points, 3 of the 6 cases, so one run per case shows only a collapse.
2. One case that flips (5 points of all cases, 17 points of holdout at one run) never counts.
3. Read holdout pass@1 only as a check after a change: the change counts as better only when tune pass@1 and holdout
   pass@1 both rise by more than their own noise, and `Holdout: better than baseline` is printed. That line alone is not enough: the
   tool prints it for any rise.
4. Turns, tokens and time are compared as means over the same cases, and only when the difference is larger than the
   spread of the baseline's own runs; with one run per case there is no spread, so they are not compared.

The runs of one case are not independent, so the real noise can be larger than these figures.

## After the merge (done by a person, not by an agent)

1. Get the owner's approval of the estimate above.
2. Make a clone for the eval only, with the whole history (no `--depth`, the cases name old commits):
   `git clone https://github.com/ihor-poliukhovych/autopilot.git autopilot-eval`.
3. In it, copy the case folders and write the settings. `.autopilot/evals/` and `.autopilot/autopilot.json` are **not committed**: the
   tracked source of the cases is this folder, and a tracked settings file would become the settings of everyone who opens a clone with Autopilot.

   ```
   mkdir -p .autopilot/evals
   cp -r docs/evals/drafts/c* .autopilot/evals/
   ```

   Then save the JSON of "Settings for the run" as `.autopilot/autopilot.json`.
4. Try one case: `autopilot eval --project /full/path/to/autopilot-eval --case c11-diff-header-name-with-b-slash --runs 1`. Give the full
   path: `autopilot eval` refuses a project registered in the workspace, and a bare name may be read as the key of one.
5. Run the set: `autopilot eval --project /full/path/to/autopilot-eval --runs 1`. Before any agent runs it checks that the test command fails
   on `baseCommit` and passes on `solutionCommit` with the hidden tests in place. A case that does not is printed as a case problem and stops the whole run; the
   fault is then in the case or in the test command, not in an agent. Any failure counts as "fails on the base", so read
   `hidden-tests-on-base.log` too.
6. Store the report (`.autopilot/out/evals/<time>/`) in this repository as `docs/eval-results/<date>-this-repository.md` with the model of each role, the Claude Code
   version, the date, and the noise band of `report.json`; keep `report.json` next to it for `--baseline`. In this stored copy, no line may
   name a case together with its outcome word, see step 7.
7. The runner refuses to start when a tracked file has a line that holds the full name of a case and one of the words `agent-ready`,
   `needs-human`, `published` or `rejected`. Keep that in mind when you edit this file.
8. Link the stored report in the section "Results on this repository" of [docs/EVALS.md](../../EVALS.md).
