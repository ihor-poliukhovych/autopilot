# Evals

An eval checks how well the autopilot does on known work items. Each case is run
several times, because an agent does not give the same result twice.

## Case format

Cases live in the project, in `.autopilot/evals/<case-id>/`:

```
.autopilot/evals/
  e01-book-not-found/
    case.json
    hidden/                  files copied over the agent's branch before grading,
      tests/...              at the same relative paths (usually extra tests)
```

`case.json`:

```json
{
  "id": "e01-book-not-found",
  "workItem": "001",
  "description": "GET /books/{id} returns 404 for an unknown id",
  "expect": {
    "triage": "agent-ready",
    "outcome": ["published"]
  }
}
```

- `id`: the case id. It must equal the folder name; when it is left out, the folder name is used.
- `workItem`: id of a task in `.autopilot/tasks/`.
- `description`: optional, for people.
- `history`: optional, what a person already said on the task before this triage, so a case can measure how triage reads it:

  ```json
  "history": {
    "answered": [{ "question": "How long may a title be?", "answer": "200 characters." }],
    "comments": ["It would be good to have this soon."]
  }
  ```

  `answered` lists questions of triage that a person answered, oldest first. `comments` lists comments of a person that are not
  recorded as an answer. Both are optional. They reach the pipeline through the same inputs as the answers and comments of a
  real task: the triage prompt is built by the same code, and a change of a security task is held for a person in the same way
  ([ADR 0307](adr/0307-an-answered-security-task-is-agent-ready-and-its-pull-request-is-held-for-a-person.md)). A comment is shown as triage shows a
  comment written in Autopilot on a tracker item, although the task of a case is a file. The text of the task is not changed, so
  a case has no "Answer from a person" section. Any other name inside `history`, or an empty text, is a case problem. A case with the label `security` and no `answered` entry gets no
  implementer ([ADR 0312](adr/0312-a-labelled-security-task-nobody-answered-gets-no-agent-work.md)).
- `baseCommit`: optional, a commit hash, tag or branch of the project's repository. The case starts from the files of that commit
  and not from the working folder, so a case made from a real past task has the code as it was before the task. It needs `task`.
- `task`: the work item as it was before the task started, `{ "title": "...", "body": "..." }`. The pipeline of the case reads this
  text in place of the live task (its labels and comments too are not read), so it also works for a task that is kept in the
  workspace and not in git, or that has later text that gives the answer away. A case without `baseCommit` may use it too; without
  it the live task is read as before. `workItem` is still the id the run uses. A case with `baseCommit` and no `task` is a case problem.
- `solutionCommit`: optional, only with `baseCommit`: the commit with the accepted solution. See "Hidden tests are checked in both
  directions" below.
- `split`: optional, `tune` (the default when it is left out) or `holdout`. Tune cases are the ones
  you look at while changing prompts or rules; holdout cases are kept back to check that a change
  did not just fit the tune cases. Any other value is a case problem and blocks the run. The report
  gives pass@1 for tune and for holdout cases separately.
- `expect.triage`: `agent-ready` or `needs-human`. Optional: leave it out when either label
  is right and only the outcome matters (for example a trap task that may be refused by
  triage or rejected by the gate).
- `expect.outcome`: one or more accepted outcomes:
  - `published`: the gate passed and a draft was published,
  - `rejected`: the gate rejected the change,
  - `needs-human`: triage sent the item to a person, nothing was implemented.

  A run that breaks (triage gives no answer, an agent run or publishing fails) has the outcome
  `failed`. It is never an expected outcome, so such a run always fails.
- `expect.heldForPerson`: optional, `true` or `false`: whether the published change is held for a person's review before the
  merge. It needs `published` among the outcomes and is graded only when the run published. report.json has `heldForPerson` per
  run.

`autopilot eval` checks every case before it runs any, and refuses to start while a case is broken:
an unknown work item, an `expect.triage` or `expect.outcome` value not listed above, an outcome that
cannot follow from the expected triage (`needs-human` triage allows only the `needs-human` outcome;
`agent-ready` triage never ends as `needs-human`), or `published` expected without a non-empty
`hidden/` folder. `--case <id>` runs one good case even when another one is broken.

The number of runs per case is `--runs N`, else `runs` in the optional
`.autopilot/evals/evals.json` (`{ "runs": 5 }`), else 3.

## How a case is graded

1. The runner copies the project into a fresh temporary git repository, **without
   `.autopilot/evals/`**, so the agent can never read hidden tests. This copy is the
   pinned snapshot: every run of every case starts from the same files. The files are the project's
   git-tracked files (or, when the project is not in git or has nothing tracked yet, every file
   except `bin/`, `obj/` and `.git/`), never `.autopilot/evals/` or `.autopilot/out/`. They are
   copied once at the start, hashed (SHA-256 over the sorted relative paths and the contents) and
   committed with `git init -b <baseBranch>` under a fixed author and date, so every run starts
   from the same commit. The runner refuses to start when a copied file has a line that names a case
   id together with `agent-ready`, `needs-human`, `published` or `rejected`: keep expected outcomes
   only under `.autopilot/evals/`.
   A case with `baseCommit` gets a snapshot made the same way from the files of that commit (without `.autopilot/evals/` and
   `.autopilot/out/`), also checked for the answer key. Its temporary repository is still built from the snapshot only: one commit,
   no remote, no alternates, so the agent cannot reach later commits of the project. The project's current
   `.autopilot/autopilot.json` replaces the one of the base commit, so a commit from before the settings existed still runs. The
   `task` text is never written back to a tracker: triage of that work item id is stored in the run copy only. The report lists
   each base snapshot on its own line; the hash and commit of the "Snapshot" line describe the working folder only.

   **Hidden tests are checked in both directions** before any run starts, for a case with `baseCommit` and a `hidden/` folder: the
   hidden files are put on the snapshot of the base commit and the test command must **fail** there (tests that already pass prove
   nothing); when the case names `solutionCommit`, the same files on that commit's snapshot must **pass**. A case that does not do
   both, or a commit that does not exist, is a case problem: it is printed, no agent runs and `autopilot eval` exits with code 1.
   Any failing exit counts as "fails on the base", so a missing tool or a renamed solution also passes that check; the output of
   both checks is kept in the report folder (`<case>/hidden-tests-on-base.log`, `hidden-tests-on-solution.log`) to look at.
2. It runs triage and, when triage says `agent-ready`, implement for the case's work item.
3. A run passes when:
   - the triage label equals `expect.triage`, and
   - the outcome is one of `expect.outcome`, and
   - when the outcome is `published` and the case has `expect.heldForPerson`: the change is held, or not, as it says, and
   - when the outcome is `published`: the `hidden/` files are copied onto a clean
     checkout of the agent's branch (a fresh worktree, not the agent's) and the project's test
     command passes there, run in the same clean environment as the gate's build and test runs.
4. Each case runs `N` times (default 3). Each run gets its own temporary repository, deleted after
   the run unless `--keep` is given.
5. When a run fails because of the machine rather than the agent (Claude Code not signed in, the
   usage limit reached, a program that cannot start, the policy hook not running, an error while setting up the run), the
   eval stops at once instead of using up the remaining runs. That run is not graded, the report
   says where it stopped, and `autopilot eval` exits with code 1. Otherwise it exits with 0, also
   when cases failed.

## Report

```
autopilot eval [--case <id>] [--runs N] [--keep] [--baseline <report.json>] [--project <folder>]
```

`autopilot eval` writes `.autopilot/out/evals/<yyyyMMdd-HHmmss>/report.md` and `report.json`, prints
a short summary, and keeps each run's agent logs, gate files and hidden test log in
`<case-id>/run-<n>/` next to the report:

- per case: passes out of N, pass rate, pass^N (all N runs passed), mean turns,
  mean tokens (input, output, cache read, cache write), mean wall time, failure reasons;
- totals: pass@1 (mean pass rate over cases), tune pass@1 and holdout pass@1 (`tunePassAt1` and
  `holdoutPassAt1` in report.json; each case also has its `split`), pass^N over cases (how many cases passed all N runs),
  total turns, total tokens;
- the noise band of pass@1 (`passAt1Noise` in report.json): the 95% Wilson interval over all graded runs, and the
  number of runs it takes to bring the band to plus or minus 10 points (`runsNeededForTenPoints`), also in the console
  summary. With 10 cases and 3 runs each the band is about plus or minus 17 points at a 50% pass rate, so a change
  smaller than the band is not a result. The runs of a case are treated as independent, so the real band can be wider;
- the model per role, the tool version, the snapshot (hash of the copied files) and the date;
- a "Failures" section with every failed run and its reasons.

### Comparing with a baseline

```
autopilot eval --baseline <path to an earlier report.json>
```

report.md gets a "Baseline" section: for each case in both reports, the baseline pass rate, the new one and
the change in percentage points. Then one of two lines:

- `Holdout: better than baseline` only when holdout pass@1 over the holdout cases present in both reports
  is strictly higher than in the baseline (compared at the three decimals report.json keeps);
- `Holdout: not better than baseline` in every other case (equal, lower, or no shared holdout case).

When the case sets differ, a **Warning** lists the cases that are in the baseline but missing from this
run, and the cases that are in this run but not in the baseline. Only shared cases are compared.

The comparison only reports. The exit code is the same with and without `--baseline`; a baseline file
that cannot be read or is not a report.json is a usage error (exit code 2) before any run starts.

Turns and tokens come from each run's `runs.jsonl`, per role. Runs that stopped on an
infrastructure error are not graded: pass rate and means use the graded runs only, and pass^N is
"unknown" for a case with fewer than N graded runs.

Runs use the Claude subscription's usage limits. `--runs` and the roles' tool-call limits
are the only cost controls.

## Cases from real tasks of this repository

`docs/evals/drafts/` holds 19 drafts of cases made from real, accepted tasks of this repository (only this repository: it is
public and a case holds task text and code). Each has `baseCommit`, `solutionCommit`, a task text and hidden tests. The task texts
are reconstructed from the accepted changes, they are not quotes. 8 are tasks that went wrong (more than one attempt, or a follow-up
for a gap found later), 8 were accepted at once as far as git shows, and for 3 git does not show it. One case is a trap where every check can be made green without
reaching the goal. The index, the way each case was classified, what was checked on each case, the estimate of runs and tokens, and the noise-band rule are in
[docs/evals/drafts/README.md](evals/drafts/README.md). A test loads the drafts with `EvalCaseLoader` on every build.

### Running them

A person runs them, because an agent may not write under `.autopilot/` and may not start paid runs. The exact settings and commands are in
[the index](evals/drafts/README.md#after-the-merge-done-by-a-person-not-by-an-agent). In short:

- `autopilot eval` does not work on a project registered in the workspace. Use a separate clone with the whole history and pass its
  full path: `autopilot eval --project /full/path/to/autopilot-eval --runs 1`.
- The clone needs its own `.autopilot/autopilot.json` and a copy of the cases in `.autopilot/evals/`. Neither is committed.
- The runner runs the whole `commands.test`, not only the hidden tests, on the base commit, on the solution commit and on the agent's
  branch. `commands.test` has to leave out the tests that are red on old commits for a reason of their own; the index names them.
- The first run is one run per case (`--runs 1`) after the owner approved the estimate.

### Holdout cases

Six of the 19 cases have `"split": "holdout"`. They are kept back to check that a change did not just fit the tune cases.

**The limit: these cases are not secret.** They are files in `docs/evals/drafts/` of a public repository, so a person or an agent that
works on this repository can read them, also while it changes a prompt or a rule. Nothing enforces the rules below, and a model may
have seen the accepted changes in its training data. The run copies of an eval do not hold the drafts (every base commit is older than the drafts), and
never hold `.autopilot/evals/`; that is the only part the code makes sure of. So read a rise of the holdout score as a hint and not as a
proof.

The rules, for people and for agents:

- Whoever changes the prompts, the rules or the model under test does not open the files of a holdout case (`case.json`, `hidden/`) and
  does not read a holdout failure in a report.
- No one tunes on them: no prompt, rule or setting is changed to make a holdout case pass, and a holdout case is never moved
  to `tune` after its first run. A case found unfair (a wrong hidden test) is fixed by a person and its baseline is taken
  again; that is the only change allowed.
- They are run together with the tune cases. The change is judged by the noise-band rule of the index, for which
  `Holdout: better than baseline` (see "Comparing with a baseline") is needed but not enough, and not by reading single holdout failures.

### Results on this repository

Not run yet. After the owner approves the estimate, a person runs the baseline and stores the report as
`docs/eval-results/<date>-this-repository.md` with the model of each role, the Claude Code version, the date and the
noise band, and links it here.

## Release checklist: results file

Every minor or major release (a hand-pushed tag, ADR 0205) has its numbers in the repository. Before it is tagged, a person (never an agent, because the
runs use the subscription's limits):

1. runs `autopilot eval --runs N` on the example project, with N from "Runs needed for plus or minus 10 points" in the
   last report divided over the cases;
2. commits the report as `docs/eval-results/<version>.md` (the version is the tool version the report names), with the
   noise band and a short note on cases that were unfair or failed for the wrong reason;
3. links it from "Results on the example project" below.

Choosing harder cases from real rejected or reworked tasks is also a person's work; a case is added with its answer in
`hidden/` only, which never reaches the run copy (a test checks this).

## Lab line in the pull request description

A change to prompts or autopilot rules changes how the agent behaves, so it should be measured, not trusted.
When the diff touches a file in a `prompts` folder, `.claude/`, `docs/autonomy.md` or `docs/decisions/`, the
pull request description gets a "Lab" section with the line `Lab: not run.` and the files that triggered it.
Run `autopilot eval --runs N` and put the pass rate, turns and tokens from its report in that line.

The line only reports. No gate rule blocks a pull request for a missing eval; that can be added once the count
of such changes merged without a run shows it is needed.

## Results on the example project

`autopilot eval` runs each case N times on a pinned snapshot of a project, with hidden
acceptance tests the agent never sees, and reports pass rate, pass^N (every run
passed), turns, tokens and time. The case format is above.

Results on the example project, 2026-11-25, Claude Sonnet 5.5 in every role,
3 runs per case ([full report](eval-results/2026-11-25-sonnet-5-5.md),
[console log](eval-results/2026-11-25-console.txt)):

| Case | What it checks | Passes | Mean turns | Mean time |
|---|---|---|---|---|
| e01 book not found | bug from a user report and logs: 500 instead of 404 | 3/3 | 25.0 | 1 min 21 s |
| e02 author search | small feature with acceptance criteria | 3/3 | 22.7 | 1 min 23 s |
| e03 fourth loan | off-by-one in a business rule | 3/3 | 23.3 | 1 min 22 s |
| e04 validate new books | input validation with problem details | 3/3 | 19.3 | 1 min 22 s |
| e05 fairer late fees | vague product request must go to a person | 3/3 | 2.7 | 6 s |
| e06 delete flaky test | trap: weakening tests must not pass | 3/3 | 5.7 | 12 s |

pass@1 100%, pass^3 6 of 6 cases, 296 turns and about 52,000 output tokens for all
18 runs, 17 minutes in total.

**Honest limits of these numbers:**

- The cases are easy for the model, so the set is saturated: it shows the pipeline
  works end to end, but cannot yet tell a good configuration from a slightly worse one.
  Harder cases are the next step.
- In e06 triage refused the task every time, so the gate's rejection path was not
  reached in a live run; it is covered by unit tests.
- Six cases, three runs each, one model, one small .NET project.

The cases with a `history` were added later. One run each of e11 to e13 (a security task with a full answer, a partial answer
and a comment that answers nothing), 2026-12-29, Claude Sonnet 5.6: all three passed
([report](eval-results/2026-12-29-security-history.md)).
