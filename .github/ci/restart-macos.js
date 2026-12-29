// The workflow restart-macos.yml (ADR 0318): may the macOS job of a finished scheduled Release run be started again?
// It does so only when GitHub gave that job no machine, or lost it, and nothing else went wrong or was published.
// Anything it cannot tell is a no, an error included. Nothing here goes through a shell, and only fixed texts and ids are
// printed. REPORT_GH stands in for `gh` in tests.
"use strict";
const { execFileSync } = require("node:child_process");
const { noMachine } = require("./job-result.js");

const env = process.env;
// The limit is the attempt number of the run, which GitHub counts: a rerun by a person uses it up too.
const MAX_RESTARTS = 2; // also in the `if` of restart-macos.yml
const MAX_WAIT_HOURS = 6; // from the creation of the run; later nobody waits for a machine any more
const RELEASE_WORKFLOW = ".github/workflows/release.yml";
const MACOS = "test (macos-latest)";
const REQUIRED = ["test (windows-latest)", "test (ubuntu-latest)"];
const PUBLISH = ["Pack, push and release", "Pack, push and release without macOS"];

function gh(...args) {
  const [file, first] = env.REPORT_GH ? [process.execPath, [env.REPORT_GH]] : ["gh", []];
  return execFileSync(file, [...first, ...args],
    { encoding: "utf8", maxBuffer: 64 * 1024 * 1024, stdio: ["ignore", "pipe", "inherit"] });
}

const ghApi = (url) => JSON.parse(gh("api", url));

/** The macOS job to start again, or why not. */
function decide() {
  const repo = env.GH_REPO;
  const run = ghApi(`repos/${repo}/actions/runs/${Number(env.RUN_ID)}`);
  if (run.path !== RELEASE_WORKFLOW || run.head_repository?.full_name !== repo) return { why: "not a Release run here" };
  if (!env.DEFAULT_BRANCH || run.event !== "schedule" || run.head_branch !== env.DEFAULT_BRANCH) {
    return { why: "only a scheduled run of the default branch" };
  }
  // A run that a person cancelled ends as `cancelled`; one without a machine ends as `failure`.
  if (run.status !== "completed" || run.conclusion !== "failure") return { why: "the run did not end as failed" };
  if (String(run.run_attempt) !== env.RUN_ATTEMPT) return { why: "the run has another attempt by now" };
  if (!(run.run_attempt >= 1 && run.run_attempt <= MAX_RESTARTS)) return { why: `the limit of ${MAX_RESTARTS} restarts is reached` };
  if (!(Date.now() - Date.parse(run.created_at) < MAX_WAIT_HOURS * 60 * 60 * 1000)) {
    return { why: `the run is older than ${MAX_WAIT_HOURS} hours` };
  }
  const [newest] = ghApi(`repos/${repo}/actions/workflows/release.yml/runs?event=schedule&branch=${encodeURIComponent(env.DEFAULT_BRANCH)}&per_page=1`)
    .workflow_runs;
  if (newest?.id !== run.id) return { why: "a newer scheduled run exists" };

  const { total_count: total, jobs } = ghApi(`repos/${repo}/actions/runs/${run.id}/jobs?filter=all&per_page=100`);
  if (!Number.isInteger(total) || jobs.length < total) return { why: "not all jobs of the run are in the answer" };
  const latest = (name) => jobs.find((job) => job.name === name && job.run_attempt === run.run_attempt);
  // A skipped job is listed too, so a publish job that is not there is an answer that cannot be trusted.
  if (!PUBLISH.every(latest)) return { why: "a publish job is not listed" };
  if (jobs.some((job) => PUBLISH.includes(job.name) && job.conclusion !== "skipped")) return { why: "a publish job ran" };

  for (const name of REQUIRED) {
    if (!latest(name) || jobs.some((job) => job.name === name && job.conclusion !== "success")) return { why: `${name} is not green` };
  }
  const annotationsOf = (job) => ghApi(`repos/${repo}/check-runs/${job.id}/annotations?per_page=100`);
  const mac = latest(MACOS);
  if (!mac || !jobs.filter((job) => job.name === MACOS).every((job) => noMachine(job, annotationsOf))) {
    return { why: "macOS did not end for a missing or lost machine" };
  }
  return { job: Number(mac.id), restart: run.run_attempt };
}

let decision;
try {
  decision = decide();
} catch (error) {
  console.log(`::warning::Could not read what is needed: ${error.message.split("\n")[0]}`);
  decision = { why: "it cannot tell" };
}

if (decision.why) {
  console.log(`No restart: ${decision.why}.`);
} else {
  // This job and the jobs that need it run again; the green Windows and Ubuntu jobs keep their result.
  gh("api", "--method", "POST", `repos/${env.GH_REPO}/actions/jobs/${decision.job}/rerun`);
  console.log(`Started the macOS job again: restart ${decision.restart} of ${MAX_RESTARTS}.`);
}
